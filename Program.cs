using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Nodes;
using OIBusOpcClassicWindows;
using Opc;
using DAServer = Opc.Da.Server;
using HDAServer = Opc.Hda.Server;

// A single process shared by every caller of this package's OpcBridge/OpcConnection. Each logical
// connection gets its own real Opc.Server, keyed by a UUID `id` — different connections can
// genuinely target different servers/hosts/modes, so there's no single shared server to fall back
// to.
//
// Naive concurrent dispatch (a bare Task.Run per incoming line) lets commands for the *same*
// connection race and execute out of order; commands on the same connection id must instead run in
// the order they arrived, while commands on different ids are free to run fully concurrently. Every
// request/response carries a `requestId` for out-of-order correlation.

// The longest response sent, in characters: a JavaScript string cannot hold much more (about 512 million), and the caller
// needs several times that memory to parse it
const int MaxResponseLength = 256_000_000;
// How long the commands still running may take to end once stdin is closed
const int DrainTimeoutMs = 30_000;

ComSecurity.Initialize();

// A command blocks its thread for as long as the server takes to answer. Past its minimum, the thread pool only adds about
// one thread per second: with one thread per CPU (the default), a few slow servers would hold back all the others.
ThreadPool.GetMinThreads(out var minWorkerThreads, out var minCompletionPortThreads);
ThreadPool.SetMinThreads(Math.Max(minWorkerThreads, 64), minCompletionPortThreads);

var servers = new ConcurrentDictionary<string, Opc.Server>();
var lastOperationByConnection = new ConcurrentDictionary<string, Task>();
var stdoutLock = new object();

// Requests and responses are lines of UTF-8 JSON, as Node.js writes and reads them. Console.In and Console.Out use the
// code page of the console instead (437, 850...): a non-ASCII host, server name or item id (an accented tag name, the
// "¥" an HDA server may end its branch names with) would reach the server garbled.
var stdin = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false));
var stdout = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false));

string? line;
while ((line = stdin.ReadLine()) != null)
{
    if (line.Length == 0)
    {
        continue;
    }
    ScheduleLine(line);
}

// Drain everything currently chained per connection before actually exiting — a short-lived piped
// run could otherwise hit stdin EOF and return before its own dispatched work executed. A server may
// never answer, though: past the time limit the process kills itself, or it would outlive the
// application that started it.
var drain = Task.WhenAll(lastOperationByConnection.Values.ToArray());
if (await Task.WhenAny(drain, Task.Delay(DrainTimeoutMs)) != drain)
{
    Process.GetCurrentProcess().Kill();
}
return 0;

void ScheduleLine(string rawLine)
{
    JsonObject request;
    string? requestId;
    string id;
    try
    {
        request = JsonNode.Parse(rawLine)!.AsObject();
        requestId = request["requestId"]?.GetValue<string>();
        id = request["id"]?.GetValue<string>() ?? "";
    }
    catch (Exception ex)
    {
        WriteResponse(Failure(Describe(ex)), null);
        return;
    }

    // Only the thread reading stdin adds operations
    var previous = lastOperationByConnection.TryGetValue(id, out var last) ? last : Task.CompletedTask;
    var operation = previous.ContinueWith(_ => ProcessRequest(request, requestId), TaskScheduler.Default);
    lastOperationByConnection[id] = operation;
    // Forgotten once done, unless another command follows it: connection ids are never reused
    operation.ContinueWith(
        done => lastOperationByConnection.TryRemove(new KeyValuePair<string, Task>(id, done)),
        TaskScheduler.Default
    );
}

void ProcessRequest(JsonObject request, string? requestId)
{
    JsonObject response;
    try
    {
        var command = request["command"]?.GetValue<string>();
        var id = request["id"]?.GetValue<string>() ?? "";
        response = command switch
        {
            "connect" => HandleConnect(id, request),
            "read" => HandleRead(id, request, ProgressOf(requestId)),
            "browse" => HandleBrowse(id, request, ProgressOf(requestId)),
            "disconnect" => HandleDisconnect(id),
            _ => Failure($"Unknown command '{command}'")
        };
    }
    catch (Exception ex)
    {
        response = Failure(Describe(ex));
    }
    WriteResponse(response, requestId);
}

void WriteResponse(JsonObject response, string? requestId)
{
    string json;
    try
    {
        json = Serialize(response, requestId);
        if (json.Length > MaxResponseLength)
        {
            json = Serialize(Failure(Describe(ResultTooLarge())), requestId);
        }
    }
    catch (Exception ex)
    {
        // Always answered: the caller would otherwise wait for this response forever
        json = Serialize(Failure(Describe(ex)), requestId);
    }
    lock (stdoutLock)
    {
        stdout.WriteLine(json);
        stdout.Flush();
    }
}

// Tells the caller, at most once per second, that a command made of several calls to the server is still getting answers:
// it gives up on a server that stopped answering, not on a long command.
Action ProgressOf(string? requestId)
{
    var lastReport = Stopwatch.GetTimestamp();
    return () =>
    {
        if (requestId == null || Stopwatch.GetElapsedTime(lastReport) < TimeSpan.FromSeconds(1))
        {
            return;
        }
        lastReport = Stopwatch.GetTimestamp();
        WriteResponse(new JsonObject { ["progress"] = true }, requestId);
    };
}

// Idempotent (skips Connect() if already connected), lazily creates the server object on first call
// per id, and on any connect failure (the server not giving its status included) disposes the server
// and evicts it from the dictionary so the next attempt starts from a fresh DCOM activation instead of
// retrying a dead COM object.
JsonObject HandleConnect(string id, JsonObject request)
{
    var host = request["host"]!.GetValue<string>();
    var serverName = request["serverName"]!.GetValue<string>();
    var mode = request["mode"]!.GetValue<string>();

    if (!servers.TryGetValue(id, out var server))
    {
        server = mode == "da"
            ? new DAServer(new OpcCom.Factory(), new URL($"opcda://{host}/{serverName}"))
            : new HDAServer(new OpcCom.Factory(), new URL($"opchda://{host}/{serverName}"));
    }

    try
    {
        if (!server.IsConnected)
        {
            server.Connect();
        }
        var serverInfo = GetServerInfo(server);
        servers[id] = server;
        return new JsonObject { ["ok"] = true, ["serverInfo"] = serverInfo };
    }
    catch (Exception)
    {
        servers.TryRemove(id, out _);
        server.Dispose();
        throw;
    }
}

// {vendorInfo, productVersion, serverState} off the server's own GetStatus() call. Opc.Da.ServerStatus
// and Opc.Hda.ServerStatus are two unrelated types (not a shared base), but expose the same field
// names by convention, so both branches extract the same three fields.
JsonObject GetServerInfo(Opc.Server server)
{
    if (server is HDAServer hdaServer)
    {
        var status = hdaServer.GetStatus();
        return new JsonObject { ["vendorInfo"] = status.VendorInfo, ["productVersion"] = status.ProductVersion, ["serverState"] = status.ServerState.ToString() };
    }
    else
    {
        var status = ((DAServer)server).GetStatus();
        return new JsonObject { ["vendorInfo"] = status.VendorInfo, ["productVersion"] = status.ProductVersion, ["serverState"] = status.ServerState.ToString() };
    }
}

JsonObject HandleRead(string id, JsonObject request, Action reportProgress)
{
    if (!servers.TryGetValue(id, out var server))
    {
        return Failure("Not connected");
    }

    var startTime = request["startTime"]!.GetValue<string>();
    var endTime = request["endTime"]!.GetValue<string>();
    var nodeIds = request["items"]!.AsArray().Select(n => n!.GetValue<string>()).ToArray();
    var values = new JsonArray();

    if (server is DAServer daServer)
    {
        ReadDaValues(daServer, nodeIds, values);
    }
    else
    {
        var aggregate = request["aggregate"]?.GetValue<string>() ?? "raw";
        var resampling = request["resampling"]?.GetValue<string>() ?? "none";
        var maxReadValues = request["maxReadValues"]?.GetValue<int>() ?? 3600;
        var intervalReadDelay = request["intervalReadDelay"]?.GetValue<int>() ?? 200;
        ReadHdaValues((HDAServer)server, startTime, endTime, aggregate, resampling, maxReadValues, intervalReadDelay, nodeIds, values, reportProgress);
    }

    return new JsonObject { ["values"] = values };
}

// One synchronous bulk Read() call, no paging — DA only ever returns current/live values, never a
// backlog. No item name mapping here: the raw `nodeId` goes straight into each value, same as
// ReadHdaValues below — callers are expected to map it back to whatever identifier they used to
// request it, since this helper never sees anything beyond the node id itself.
void ReadDaValues(DAServer server, string[] nodeIds, JsonArray values)
{
    var itemsToRead = nodeIds.Select(nodeId => new Opc.Da.Item(new ItemIdentifier(nodeId))).ToArray();
    var results = server.Read(itemsToRead);
    foreach (Opc.Da.ItemValueResult itemValue in results)
    {
        if (itemValue.Value == null)
        {
            continue;
        }
        values.Add(new JsonObject
        {
            ["nodeId"] = itemValue.ItemName,
            ["timestamp"] = FormatInstant(itemValue.Timestamp),
            ["value"] = string.Format(CultureInfo.InvariantCulture, "{0}", itemValue.Value),
            ["quality"] = $"0x{(int)itemValue.Quality.QualityBits:X}"
        });
    }
}

// Manual pagination: HDA queries over a wide time range can return more values than fit in one
// response (`ResultID.Hda.S_MOREDATA`), so this loops until no item has more data, sleeping
// `intervalReadDelay` ms between pages (a deliberate pacing choice, not a bug).
//
// All the items of a call share its start time, but the page of a fast-changing item covers less time
// than the one of a slow one. Each page starts from the item that is the furthest behind, and leaves
// out the items so far ahead that this page should not reach them: they would only read again what they
// already have. The values an item reads twice are skipped.
//
// Times are compared in UTC: the OPC library gives local ones, which go back one hour when daylight
// saving time ends. An item whose server announces more data, but gives none after the last value read,
// is not read further: asking again would return the same page forever.
void ReadHdaValues(
    HDAServer server,
    string startTime,
    string endTime,
    string aggregate,
    string resampling,
    int maxReadValues,
    int intervalReadDelay,
    string[] nodeIds,
    JsonArray values,
    Action reportProgress
)
{
    var intervalStartTime = ParseInstant(startTime);
    var intervalEndTime = new Opc.Hda.Time(ParseInstant(endTime));
    var aggregateId = GetAggregateId(aggregate);
    var isRaw = aggregate == "raw";
    // An item asked twice is read once: its values are the same
    var remaining = server.CreateItems(nodeIds.Distinct().Select(nodeId => new ItemIdentifier(nodeId)).ToArray())
        .Select(item => new HdaItemReading(isRaw ? new Opc.Hda.Item(item) : new Opc.Hda.Item(item) { AggregateID = aggregateId }, intervalStartTime))
        .ToList();

    try
    {
        long length = 0;
        var pageDuration = TimeSpan.Zero;
        while (remaining.Count > 0)
        {
            var pageStartTime = remaining.Min(item => item.Position);
            var page = remaining.Where(item => item.Position == pageStartTime || item.Position < pageStartTime + pageDuration).ToArray();
            var items = page.Select(item => item.Item).ToArray();
            var results = isRaw
                ? server.ReadRaw(new Opc.Hda.Time(pageStartTime), intervalEndTime, maxReadValues, false, items)
                : server.ReadProcessed(new Opc.Hda.Time(pageStartTime), intervalEndTime, GetResampleInterval(resampling), items);
            reportProgress();

            var drained = new List<HdaItemReading>();
            // The results are in the order of the items
            for (var index = 0; index < page.Length; index++)
            {
                var item = page[index];
                var hasNewValue = false;
                foreach (var itemValue in item.TakeNewValues(results[index]))
                {
                    hasNewValue = true;
                    if (itemValue.Value == null)
                    {
                        continue;
                    }
                    var value = string.Format(CultureInfo.InvariantCulture, "{0}", itemValue.Value);
                    values.Add(new JsonObject
                    {
                        ["nodeId"] = item.Item.ItemName,
                        ["timestamp"] = FormatInstant(itemValue.Timestamp),
                        ["value"] = value,
                        ["quality"] = $"0x{(int)itemValue.Quality.QualityBits + (int)itemValue.HistorianQuality:X}"
                    });
                    length += MinimumLength(item.Item.ItemName, value);
                }
                var hasMoreData = results[index].ResultID == Opc.ResultID.Hda.S_MOREDATA;
                // An item ahead of the page may have only read again what it has: it is asked again from its own position
                if (!hasMoreData || (!hasNewValue && item.PositionBeforePage == pageStartTime))
                {
                    drained.Add(item);
                }
            }
            if (length > MaxResponseLength)
            {
                throw ResultTooLarge();
            }

            remaining.RemoveAll(drained.Contains);
            if (drained.Count > 0)
            {
                server.ReleaseItems(drained.Select(item => item.Item).ToArray());
            }
            if (remaining.Count > 0)
            {
                pageDuration = remaining.Min(item => item.Position) - pageStartTime;
                Thread.Sleep(intervalReadDelay);
            }
        }
    }
    catch (Exception)
    {
        try
        {
            server.ReleaseItems(remaining.Select(item => item.Item).ToArray());
        }
        catch (Exception)
        {
            // Best effort: the connection may be lost
        }
        throw;
    }
}

JsonObject HandleBrowse(string id, JsonObject request, Action reportProgress)
{
    if (!servers.TryGetValue(id, out var server))
    {
        return Failure("Not connected");
    }

    var nodeId = request["nodeId"]?.GetValue<string>() ?? "";
    var recursive = request["recursive"]?.GetValue<bool>() ?? false;

    var nodes = server is DAServer daServer
        ? BrowseDaNodes(daServer, nodeId, recursive, reportProgress)
        : BrowseHdaNodes((HDAServer)server, nodeId, recursive, reportProgress);

    return new JsonObject { ["nodes"] = nodes };
}

JsonArray BrowseDaNodes(DAServer server, string nodeId, bool recursive, Action reportProgress)
{
    var browseElements = BrowseDaLevel(server, nodeId, reportProgress);
    return ToNodeArray(
        browseElements,
        e => e.Name,
        e => e.ItemName,
        e => e.IsItem,
        e => e.HasChildren,
        child => BrowseDaNodes(server, child, recursive, reportProgress),
        recursive
    );
}

// The elements of one DA branch, every page of them: a DA 3.0 server may split a branch in several pages even when no
// maximum is asked, the next ones fetched with BrowseNext until it returns no position. A page may be empty (a server
// bounding the time of each call). A server telling there is more without a continuation point starts over at
// BrowseNext: a page of elements all seen already ends the browse, and so do too many empty pages in a row.
Opc.Da.BrowseElement[] BrowseDaLevel(DAServer server, string nodeId, Action reportProgress)
{
    const int maxEmptyPages = 100;
    var elements = new List<Opc.Da.BrowseElement>();
    var seen = new HashSet<(string?, string?)>();
    var emptyPages = 0;
    var page = server.Browse(new ItemIdentifier(nodeId), new Opc.Da.BrowseFilters(), out var position);
    try
    {
        while (true)
        {
            reportProgress();
            var added = 0;
            foreach (var element in page ?? [])
            {
                if (seen.Add((element.ItemName, element.Name)))
                {
                    elements.Add(element);
                    added++;
                }
            }
            var pageSize = page?.Length ?? 0;
            emptyPages = pageSize == 0 ? emptyPages + 1 : 0;
            if (position == null || (pageSize > 0 && added == 0) || emptyPages > maxEmptyPages)
            {
                return elements.ToArray();
            }
            page = server.BrowseNext(ref position);
        }
    }
    finally
    {
        position?.Dispose();
    }
}

JsonArray BrowseHdaNodes(HDAServer server, string nodeId, bool recursive, Action reportProgress)
{
    var browser = server.CreateBrowser(Array.Empty<Opc.Hda.BrowseFilter>(), out _);
    try
    {
        var browseElements = browser.Browse(new ItemIdentifier(nodeId));
        reportProgress();
        return ToNodeArray(
            browseElements,
            e => e.Name,
            e => e.ItemName,
            e => e.IsItem,
            e => e.HasChildren,
            child => BrowseHdaNodes(server, child, recursive, reportProgress),
            recursive
        );
    }
    finally
    {
        browser.Dispose();
    }
}

// Shared tree-building shape for DA's Opc.Da.BrowseElement[] and HDA's Opc.Hda.BrowseElement[] —
// same fields on both (Name/ItemName/IsItem/HasChildren), just two unrelated types, so this takes
// field accessors instead of a common interface.
//
// An element the server gives no id for (the HDA wrapper leaves it null when it can't move into a branch or get the id
// of an item) is left out: it can be neither read nor browsed, and browsing it as "" would browse the root again, a
// recursive browse never ending.
JsonArray ToNodeArray<T>(
    T[]? browseElements,
    Func<T, string> getName,
    Func<T, string?> getItemName,
    Func<T, bool> getIsItem,
    Func<T, bool> getHasChildren,
    Func<string, JsonArray> browseChildren,
    bool recursive
)
{
    var nodes = new JsonArray();
    if (browseElements == null)
    {
        return nodes;
    }
    foreach (var element in browseElements)
    {
        var hasChildren = getHasChildren(element);
        var itemName = getItemName(element);
        if (string.IsNullOrEmpty(itemName))
        {
            continue;
        }
        nodes.Add(new JsonObject
        {
            ["name"] = getName(element),
            ["nodeId"] = itemName,
            ["isItem"] = getIsItem(element),
            ["hasChildren"] = hasChildren,
            ["nodes"] = hasChildren && recursive ? browseChildren(itemName) : new JsonArray()
        });
    }
    return nodes;
}

JsonObject HandleDisconnect(string id)
{
    if (!servers.TryRemove(id, out var server))
    {
        return new JsonObject { ["ok"] = true }; // already disconnected — treated as success, not an error
    }
    // Disconnects from the server too, and does not fail when the connection is already lost
    server.Dispose();
    return new JsonObject { ["ok"] = true };
}

// Maps an aggregate name to the OPC HDA aggregate ID it corresponds to. Any unrecognized aggregate
// name (including a genuinely invalid one) defaults to 0 (raw).
int GetAggregateId(string aggregate) => aggregate switch
{
    "raw" => 0,
    "interpolative" => 1,
    "total" => 2,
    "average" => 3,
    "time-average" => 4,
    "count" => 5,
    "stdev" => 6,
    "minimum-actual-time" => 7,
    "minimum" => 8,
    "maximum-actual-time" => 9,
    "maximum" => 10,
    "start" => 11,
    "end" => 12,
    "delta" => 13,
    "reg-slope" => 14,
    "reg-const" => 15,
    "reg-dev" => 16,
    "variance" => 17,
    "range" => 18,
    "duration-good" => 19,
    "duration-bad" => 20,
    "percent-good" => 21,
    "percent-bad" => 22,
    "worst-quality" => 23,
    "annotations" => 24,
    _ => 0
};

// Maps a resampling name to the interval (in seconds) OPC HDA's ReadProcessed expects. Deliberately
// defaults to 0 ("none") for any unrecognized value, so an invalid or missing resampling setting
// degrades to "no resampling" rather than throwing.
decimal GetResampleInterval(string resampling) => resampling switch
{
    "none" => 0,
    "1s" => 1,
    "10s" => 10,
    "30s" => 30,
    "1min" => 60,
    "1h" => 3600,
    "1d" => 3600 * 24,
    _ => 0
};

static string FormatInstant(DateTime timestamp) => timestamp.ToUniversalTime().ToString("yyyy'-'MM'-'dd'T'HH':'mm':'ss'.'fff'Z'", CultureInfo.InvariantCulture);

// An instant without offset is a local time
static DateTime ParseInstant(string instant) => DateTimeOffset.Parse(instant, CultureInfo.InvariantCulture).UtcDateTime;

static string Serialize(JsonObject response, string? requestId)
{
    if (requestId != null)
    {
        response["requestId"] = requestId;
    }
    return response.ToJsonString();
}

// The least a value takes in a response: its id and its text, and about 70 characters for the rest
static int MinimumLength(string nodeId, string value) => nodeId.Length + value.Length + 70;

static HelperException ResultTooLarge() => new($"The result is larger than {MaxResponseLength / 1_000_000} MB: read less data at once");

// The messages of an exception and of the ones that caused it, on one line and without stack trace. The errors of OPC, COM
// and the helper itself carry a meaningful message; anything else is prefixed with its type.
static string Describe(Exception exception)
{
    var messages = new List<string>();
    for (var current = exception; current != null; current = current.InnerException)
    {
        var message = string.Join(": ", current.Message.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        if (current is COMException)
        {
            message = $"0x{current.HResult:X8} {message}";
        }
        else if (current is not (ResultIDException or HelperException))
        {
            message = $"{current.GetType().Name}: {message}";
        }
        if (!messages.Contains(message))
        {
            messages.Add(message);
        }
    }
    return string.Join(" - ", messages);
}

static JsonObject Failure(string error) => new() { ["error"] = error };

// An error of the helper itself
sealed class HelperException(string message) : Exception(message);

// How far an item is read by ReadHdaValues
sealed class HdaItemReading(Opc.Hda.Item item, DateTime startTime)
{
    // The time of the last value read, in UTC, and how many of the values read have this time: a page can end in the middle of
    // them. Null before the first value.
    private DateTime? lastTime;
    private int countAtLastTime;

    public Opc.Hda.Item Item { get; } = item;

    // Where to read the item from, in UTC
    public DateTime Position => lastTime > startTime ? lastTime.Value : startTime;

    // Its position when its last page was read
    public DateTime PositionBeforePage { get; private set; }

    // The values of a page this item has not read yet, and moves its position past them
    public List<Opc.Hda.ItemValue> TakeNewValues(Opc.Hda.ItemValueCollection page)
    {
        PositionBeforePage = Position;
        var newValues = new List<Opc.Hda.ItemValue>();
        var previousTime = lastTime;
        var alreadyRead = countAtLastTime;
        foreach (Opc.Hda.ItemValue value in page)
        {
            var time = value.Timestamp.ToUniversalTime();
            if (time < previousTime || (time == previousTime && alreadyRead-- > 0))
            {
                continue;
            }
            newValues.Add(value);
            if (lastTime == null || time > lastTime)
            {
                lastTime = time;
                countAtLastTime = 0;
            }
            if (time == lastTime)
            {
                countAtLastTime++;
            }
        }
        return newValues;
    }
}
