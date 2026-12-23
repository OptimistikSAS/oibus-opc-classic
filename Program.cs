using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using OIBusOpcClassicWindows;
using Opc;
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
// How many elements of a branch are browsed at once, when the OPC library calls the server for each of them
const int BrowsePageSize = 100;
// The deepest branch a recursive browse goes to: a server may give an address space that never ends
const int MaxBrowseDepth = 200;
// The least a node takes in a response, without its name and its id
const int MinimumNodeLength = 68;
// How long to wait for another connection to create its items (see CreateItems)
const int CreateItemsWaitMs = 200;

ComSecurity.Initialize();

// A command blocks its thread for as long as the server takes to answer. Past its minimum, the thread pool only adds about
// one thread per second: with one thread per CPU (the default), a few slow servers would hold back all the others.
ThreadPool.GetMinThreads(out var minWorkerThreads, out var minCompletionPortThreads);
ThreadPool.SetMinThreads(Math.Max(minWorkerThreads, 64), minCompletionPortThreads);

var servers = new ConcurrentDictionary<string, Opc.Server>();
var lastOperationByConnection = new ConcurrentDictionary<string, Task>();
// The connections whose disconnect command was received, but not processed yet
var closingConnections = new ConcurrentDictionary<string, bool>();
var createItemsLock = new object();
var stdoutLock = new object();
var arrayOptions = new JsonSerializerOptions { NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals };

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
        if (request["command"]?.ToString() == "disconnect")
        {
            closingConnections[id] = true;
        }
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
            "read" => HandleRead(id, request, ProgressOf(id, requestId)),
            "browse" => HandleBrowse(id, request, ProgressOf(id, requestId)),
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
// it gives up on a server that stopped answering, not on a long command. Called between two calls, it also ends the command
// (by throwing) once its connection is being closed: nothing waits for the rest.
Action ProgressOf(string id, string? requestId)
{
    var lastReport = Stopwatch.GetTimestamp();
    return () =>
    {
        if (closingConnections.ContainsKey(id))
        {
            throw new HelperException("Connection closed before the end of the request");
        }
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
    var itemErrors = new JsonArray();

    if (server is DAServer daServer)
    {
        ReadDaValues(daServer, nodeIds, values, itemErrors);
    }
    else
    {
        var aggregate = request["aggregate"]?.GetValue<string>() ?? "raw";
        var resampling = request["resampling"]?.GetValue<string>() ?? "none";
        var maxReadValues = request["maxReadValues"]?.GetValue<int>() ?? 3600;
        var intervalReadDelay = request["intervalReadDelay"]?.GetValue<int>() ?? 200;
        ReadHdaValues((HDAServer)server, startTime, endTime, aggregate, resampling, maxReadValues, intervalReadDelay, nodeIds, values, itemErrors, reportProgress);
    }

    var response = new JsonObject { ["values"] = values };
    if (itemErrors.Count > 0)
    {
        response["itemErrors"] = itemErrors;
    }
    return response;
}

// One synchronous bulk Read() call, no paging — DA only ever returns current/live values, never a
// backlog. No item name mapping here: the raw `nodeId` goes straight into each value, same as
// ReadHdaValues below — callers are expected to map it back to whatever identifier they used to
// request it, since this helper never sees anything beyond the node id itself.
void ReadDaValues(DAServer server, string[] nodeIds, JsonArray values, JsonArray itemErrors)
{
    var itemsToRead = nodeIds.Select(nodeId => new Opc.Da.Item(new ItemIdentifier(nodeId))).ToArray();
    var results = server.Read(itemsToRead);
    foreach (Opc.Da.ItemValueResult itemValue in results)
    {
        if (itemValue.ResultID.Failed())
        {
            itemErrors.Add(ItemError(itemValue.ItemName, DescribeResult(itemValue.ResultID)));
            continue;
        }
        if (itemValue.Value == null)
        {
            continue;
        }
        values.Add(new JsonObject
        {
            ["nodeId"] = itemValue.ItemName,
            ["timestamp"] = FormatInstant(itemValue.Timestamp),
            ["value"] = FormatValue(itemValue.Value),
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
// saving time ends.
//
// A page may hold nothing new although the server announces more data. When it is full of values with the
// same time, a page twice as long is asked. Otherwise, the item is read from just after this time (from one
// second after it if the server gives the same values again: it does not look at fractions of seconds), which
// tells two servers apart: one that cannot give all the values of a time (the item is reported in
// `itemErrors`, and read further), and one that always announces more data (the item is fully read).
//
// An item the server cannot read is reported in `itemErrors` too, the other ones being read normally.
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
    JsonArray itemErrors,
    Action reportProgress
)
{
    var intervalStartTime = ParseInstant(startTime);
    var intervalEndTime = new Opc.Hda.Time(ParseInstant(endTime));
    var aggregateId = GetAggregateId(aggregate);
    var isRaw = aggregate == "raw";
    // An item asked twice is read once: its values are the same
    var createdItems = CreateItems(server, nodeIds.Distinct().Select(nodeId => new ItemIdentifier(nodeId)).ToArray());
    foreach (var item in createdItems.Where(item => item.ResultID.Failed()))
    {
        itemErrors.Add(ItemError(item.ItemName, DescribeResult(item.ResultID)));
    }
    var remaining = createdItems
        .Where(item => !item.ResultID.Failed())
        .Select(item => new HdaItemReading(isRaw ? new Opc.Hda.Item(item) : new Opc.Hda.Item(item) { AggregateID = aggregateId }, intervalStartTime))
        .ToList();

    try
    {
        long length = 0;
        var pageLength = maxReadValues;
        var pageDuration = TimeSpan.Zero;
        while (remaining.Count > 0)
        {
            reportProgress();
            var pageStartTime = remaining.Min(item => item.Position);
            var page = remaining.Where(item => item.Position == pageStartTime || item.Position < pageStartTime + pageDuration).ToArray();
            var items = page.Select(item => item.Item).ToArray();
            var results = isRaw
                ? server.ReadRaw(new Opc.Hda.Time(pageStartTime), intervalEndTime, pageLength, false, items)
                : server.ReadProcessed(new Opc.Hda.Time(pageStartTime), intervalEndTime, GetResampleInterval(resampling), items);
            reportProgress();

            var drained = new List<HdaItemReading>();
            var needsLongerPage = false;
            // The results are in the order of the items
            for (var index = 0; index < page.Length; index++)
            {
                var item = page[index];
                if (results[index].ResultID.Failed())
                {
                    itemErrors.Add(ItemError(item.Item.ItemName, DescribeResult(results[index].ResultID)));
                    drained.Add(item);
                    continue;
                }
                var hasNewValue = false;
                foreach (var itemValue in item.TakeNewValues(results[index]))
                {
                    hasNewValue = true;
                    if (itemValue.Value == null)
                    {
                        continue;
                    }
                    var value = FormatValue(itemValue.Value);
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
                var isBehind = item.PositionBeforePage == pageStartTime;
                // There is more after the skipped time, or nothing more at all: what the server announced was at this time
                if (item.SkippedTime is { } skippedTime && (hasNewValue || (isBehind && !hasMoreData)))
                {
                    itemErrors.Add(ItemError(item.Item.ItemName, $"Values around {FormatInstant(skippedTime)} may be missing: the server announces more of them than it gives"));
                    item.SkippedTime = null;
                }
                if (!hasMoreData)
                {
                    drained.Add(item);
                }
                else if (hasNewValue)
                {
                    item.LengthWithoutNewValue = 0;
                }
                else if (isBehind)
                {
                    var count = results[index].Count;
                    // Neither helps with an aggregate: it has no page length, and another start time would move its intervals
                    if (isRaw && count >= pageLength && count > item.LengthWithoutNewValue)
                    {
                        item.LengthWithoutNewValue = count;
                        needsLongerPage = true;
                    }
                    else if (!isRaw || !item.TrySkipLastTime(count > 0, intervalEndTime.AbsoluteTime))
                    {
                        // Full pages of the values already read, even from just after them
                        if (count > 0 && item.LengthWithoutNewValue > 0)
                        {
                            itemErrors.Add(ItemError(item.Item.ItemName, $"The server announces more values, but gives none after the ones of {FormatInstant(item.Position)}"));
                        }
                        drained.Add(item);
                    }
                }
            }
            if (length > MaxResponseLength)
            {
                throw ResultTooLarge();
            }

            pageLength = needsLongerPage ? (int)Math.Min(pageLength * 2L, int.MaxValue) : maxReadValues;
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

// The OPC library numbers the items of every connection with one counter that is not thread-safe, before it calls the
// server: two connections creating items at once can get the same number, which fails one of them. They take turns, but a
// server slow to answer does not hold back the others: past a short wait, its numbering is over, and a new lock is used.
IdentifiedResult[] CreateItems(HDAServer server, ItemIdentifier[] items)
{
    while (true)
    {
        var currentLock = Volatile.Read(ref createItemsLock);
        if (!Monitor.TryEnter(currentLock, CreateItemsWaitMs))
        {
            Interlocked.CompareExchange(ref createItemsLock, new object(), currentLock);
            continue;
        }
        try
        {
            return server.CreateItems(items);
        }
        finally
        {
            Monitor.Exit(currentLock);
        }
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

    var state = new BrowseState(nodeId);
    var nodes = server is DAServer daServer
        ? BrowseDaNodes(daServer, nodeId, recursive, state, reportProgress)
        : BrowseHdaNodes((HDAServer)server, nodeId, recursive, state, reportProgress);

    return new JsonObject { ["nodes"] = nodes };
}

JsonArray BrowseDaNodes(DAServer server, string nodeId, bool recursive, BrowseState state, Action reportProgress)
{
    var browseElements = BrowseDaLevel(server, nodeId, state, reportProgress);
    return ToNodeArray(
        browseElements,
        e => e.Name,
        e => e.ItemName,
        e => e.IsItem,
        e => e.HasChildren,
        child => BrowseDaNodes(server, child, recursive, state, reportProgress),
        recursive,
        state
    );
}

// The elements of one DA branch, every page of them: a DA 3.0 server may split a branch in several pages even when no
// maximum is asked, the next ones fetched with BrowseNext until it returns no position. A page may be empty (a server
// bounding the time of each call). A server telling there is more without a continuation point starts over at
// BrowseNext: a page of elements all seen already ends the browse, and so do too many empty pages in a row.
//
// The OPC library browses a DA 2.0 server itself, with several calls per element: it is asked for pages, so that progress is
// reported between them. It lists the branches, then the items: an element that is both comes twice, and is kept once. A page
// of elements all seen already means that the server starts one of these two lists again, so that the other one may be missing.
Opc.Da.BrowseElement[] BrowseDaLevel(DAServer server, string nodeId, BrowseState state, Action reportProgress)
{
    const int maxEmptyPages = 100;
    var elements = new List<Opc.Da.BrowseElement>();
    var listed = new HashSet<(string?, string?)>();
    var seen = new HashSet<(string?, string?, bool)>();
    var emptyPages = 0;
    var filters = new Opc.Da.BrowseFilters { MaxElementsReturned = server.IsDa20 ? BrowsePageSize : 0 };
    var page = server.Browse(new ItemIdentifier(nodeId), filters, out var position);
    try
    {
        while (true)
        {
            reportProgress();
            var hasNewElement = false;
            foreach (var element in page ?? [])
            {
                hasNewElement |= seen.Add((element.ItemName, element.Name, element.HasChildren));
                if (listed.Add((element.ItemName, element.Name)))
                {
                    elements.Add(element);
                    CountNode(state, element.ItemName, element.Name);
                }
            }
            var pageSize = page?.Length ?? 0;
            emptyPages = pageSize == 0 ? emptyPages + 1 : 0;
            var startsOver = pageSize > 0 && !hasNewElement;
            if (position == null || (startsOver && !server.IsDa20) || emptyPages > maxEmptyPages)
            {
                return elements.ToArray();
            }
            if (startsOver)
            {
                throw EndlessBranch(nodeId);
            }
            page = server.BrowseNext(ref position);
        }
    }
    finally
    {
        position?.Dispose();
    }
}

JsonArray BrowseHdaNodes(HDAServer server, string nodeId, bool recursive, BrowseState state, Action reportProgress)
{
    var browser = server.CreateBrowser(Array.Empty<Opc.Hda.BrowseFilter>(), out _);
    try
    {
        var browseElements = BrowseHdaLevel(browser, nodeId, state, reportProgress);
        return ToNodeArray(
            browseElements,
            e => e.Name,
            e => e.ItemName,
            e => e.IsItem,
            e => e.HasChildren,
            child => BrowseHdaNodes(server, child, recursive, state, reportProgress),
            recursive,
            state
        );
    }
    finally
    {
        browser.Dispose();
    }
}

// The elements of one HDA branch. The OPC library makes several calls per element: they are read by pages, so that progress is
// reported between them. As for DA 2.0, a page of elements all seen already means that the server starts its list again.
Opc.Hda.BrowseElement[] BrowseHdaLevel(Opc.Hda.IBrowser browser, string nodeId, BrowseState state, Action reportProgress)
{
    var elements = new List<Opc.Hda.BrowseElement>();
    var seen = new HashSet<(string?, string?, bool)>();
    var page = browser.Browse(new ItemIdentifier(nodeId), BrowsePageSize, out var position);
    try
    {
        while (true)
        {
            reportProgress();
            var hasNewElement = false;
            foreach (var element in page)
            {
                if (seen.Add((element.ItemName, element.Name, element.HasChildren)))
                {
                    hasNewElement = true;
                    elements.Add(element);
                    CountNode(state, element.ItemName, element.Name);
                }
            }
            if (position == null)
            {
                return elements.ToArray();
            }
            if (page.Length > 0 && !hasNewElement)
            {
                throw EndlessBranch(nodeId);
            }
            page = browser.BrowseNext(BrowsePageSize, ref position);
        }
    }
    finally
    {
        position?.Dispose();
    }
}

// Refuses a browse too large to be answered while it goes on, rather than once its nodes have filled the memory
void CountNode(BrowseState state, string? nodeId, string? name)
{
    if (string.IsNullOrEmpty(nodeId))
    {
        return; // Left out of the response
    }
    state.Length += nodeId.Length + (name?.Length ?? 0) + MinimumNodeLength;
    if (state.Length > MaxResponseLength)
    {
        throw ResultTooLarge();
    }
}

// Shared tree-building shape for DA's Opc.Da.BrowseElement[] and HDA's Opc.Hda.BrowseElement[] —
// same fields on both (Name/ItemName/IsItem/HasChildren), just two unrelated types, so this takes
// field accessors instead of a common interface.
//
// An element the server gives no id for (the HDA wrapper leaves it null when it can't move into a branch or get the id
// of an item) is left out: it can be neither read nor browsed, and browsing it as "" would browse the root again, a
// recursive browse never ending. For the same reason, a recursive browse has a maximum depth, and gives the children of a
// branch once: where it is found again (under itself, or under another branch), it is listed without them.
JsonArray ToNodeArray<T>(
    T[]? browseElements,
    Func<T, string> getName,
    Func<T, string?> getItemName,
    Func<T, bool> getIsItem,
    Func<T, bool> getHasChildren,
    Func<string, JsonArray> browseChildren,
    bool recursive,
    BrowseState state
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
            ["nodes"] = hasChildren && recursive ? BrowseBranch(itemName) : new JsonArray()
        });
    }
    return nodes;

    JsonArray BrowseBranch(string branch)
    {
        if (!state.Branches.Add(branch))
        {
            return new JsonArray();
        }
        if (++state.Depth > MaxBrowseDepth)
        {
            throw new HelperException($"The address space has more than {MaxBrowseDepth} levels: browse it one level at a time");
        }
        var children = browseChildren(branch);
        state.Depth--;
        return children;
    }
}

JsonObject HandleDisconnect(string id)
{
    closingConnections.TryRemove(id, out _);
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

// The text of a value. An array is written as JSON: its own text is only the name of its type.
string FormatValue(object value) => value is Array array
    ? JsonSerializer.Serialize(array.Cast<object?>(), arrayOptions)
    : string.Format(CultureInfo.InvariantCulture, "{0}", value);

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

static HelperException EndlessBranch(string nodeId) => new($"The server lists the elements of the branch '{nodeId}' again and again");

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

static JsonObject ItemError(string nodeId, string error) => new() { ["nodeId"] = nodeId, ["error"] = error };

static string DescribeResult(Opc.ResultID result) => result.Code == -1 ? result.ToString() : $"{result} (0x{result.Code:X8})";

// An error of the helper itself
sealed class HelperException(string message) : Exception(message);

// A DA server that tells which version of the specification it is accessed with
sealed class DAServer(Opc.Factory factory, URL url) : Opc.Da.Server(factory, url)
{
    public bool IsDa20 => m_server is OpcCom.Da20.Server;
}

// What a browse went through so far
sealed class BrowseState(string rootId)
{
    // The branches whose children are, or will be, in the response
    public HashSet<string> Branches { get; } = [rootId];

    public int Depth { get; set; }

    // The least the nodes found so far take in the response
    public long Length { get; set; }
}

// How far an item is read by ReadHdaValues
sealed class HdaItemReading(Opc.Hda.Item item, DateTime startTime)
{
    // The time of the last value read, in UTC, and how many of the values read have this time: a page can end in the middle of
    // them. Null before the first value.
    private DateTime? lastTime;
    private int countAtLastTime;

    public Opc.Hda.Item Item { get; } = item;

    // Where to read the item from, in UTC
    public DateTime Position => SkippedTime + skippedDuration ?? (lastTime > startTime ? lastTime.Value : startTime);

    // The time of the last value read when the item is read from after it, instead of from it
    public DateTime? SkippedTime { get; set; }
    private TimeSpan skippedDuration;

    // Its position when its last page was read
    public DateTime PositionBeforePage { get; private set; }

    // How many values its last full page had when none of them was new, although the server announced more. 0 otherwise.
    public int LengthWithoutNewValue { get; set; }

    // Reads the item from just after its last value, then from one second after it when this gave the same values again. False
    // when neither is left to try, or when the read ends before.
    public bool TrySkipLastTime(bool gaveValues, DateTime endTime)
    {
        var duration = SkippedTime == null ? TimeSpan.FromTicks(1) : TimeSpan.FromSeconds(1);
        if (lastTime == null || lastTime + duration >= endTime || (SkippedTime != null && (!gaveValues || skippedDuration == duration)))
        {
            return false;
        }
        SkippedTime = lastTime;
        skippedDuration = duration;
        return true;
    }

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
