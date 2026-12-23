using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace OIBusOpcClassicWindows;

/// <summary>
/// The security of the DCOM calls this process makes to the OPC servers.
///
/// A process that says nothing gets the defaults of the machine (dcomcnfg): usually, the account is only authenticated when
/// connecting. The authentication level is raised to "packet integrity" (each call is signed) unless the machine asks for
/// more (6, "packet privacy", also encrypts them). It is the level Windows itself requires to activate a remote DCOM server since its updates of March 2023
/// (KB5004442): a server that can be activated accepts it. The impersonation level stays the one of the machine.
///
/// A server that cannot authenticate the account running the helper at all (a machine that does not know it, reached
/// anonymously) refuses such calls: OIBUS_OPC_CLASSIC_DCOM_SECURITY=machine keeps the defaults of the machine.
/// </summary>
internal static class ComSecurity
{
    private const string EnvironmentVariable = "OIBUS_OPC_CLASSIC_DCOM_SECURITY";
    private const int AuthenticationLevelPacketIntegrity = 5; // RPC_C_AUTHN_LEVEL_PKT_INTEGRITY
    private const int AuthenticationLevelPacketPrivacy = 6; // RPC_C_AUTHN_LEVEL_PKT_PRIVACY
    private const int ImpersonationLevelIdentify = 2; // RPC_C_IMP_LEVEL_IDENTIFY
    private const int ImpersonationLevelDelegate = 4; // RPC_C_IMP_LEVEL_DELEGATE

    /// <summary>To be called before any other use of COM: the security of a process is set once.</summary>
    public static void Initialize()
    {
        if (!OperatingSystem.IsWindows() || Environment.GetEnvironmentVariable(EnvironmentVariable) == "machine")
        {
            return;
        }
        using var defaults = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Ole");
        var authenticationLevel = Math.Clamp(
            defaults?.GetValue("LegacyAuthenticationLevel") as int? ?? 0,
            AuthenticationLevelPacketIntegrity,
            AuthenticationLevelPacketPrivacy
        );
        var impersonationLevel = Math.Clamp(
            defaults?.GetValue("LegacyImpersonationLevel") as int? ?? ImpersonationLevelIdentify,
            ImpersonationLevelIdentify,
            ImpersonationLevelDelegate
        );

        CoInitializeEx(IntPtr.Zero, 0 /* COINIT_MULTITHREADED */);
        var result = CoInitializeSecurity(
            IntPtr.Zero,
            -1,
            IntPtr.Zero,
            IntPtr.Zero,
            (uint)authenticationLevel,
            (uint)impersonationLevel,
            IntPtr.Zero,
            0 /* EOAC_NONE */,
            IntPtr.Zero
        );
        if (result < 0)
        {
            // Not worth refusing to work: the calls then have the security of the machine, as without this class
            Console.Error.WriteLine($"DCOM security could not be set (0x{result:X8}), the defaults of the machine apply");
        }
    }

    [DllImport("ole32.dll")]
    private static extern int CoInitializeEx(IntPtr reserved, uint coInit);

    [DllImport("ole32.dll")]
    private static extern int CoInitializeSecurity(
        IntPtr securityDescriptor,
        int authenticationServiceCount,
        IntPtr authenticationServices,
        IntPtr reserved1,
        uint authenticationLevel,
        uint impersonationLevel,
        IntPtr authenticationList,
        uint capabilities,
        IntPtr reserved3
    );
}
