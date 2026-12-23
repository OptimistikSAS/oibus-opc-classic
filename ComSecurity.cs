using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32;

namespace OIBusOpcClassicWindows;

/// <summary>
/// The security of the DCOM calls this process makes to the OPC servers.
///
/// A process that says nothing gets the defaults of the machine (dcomcnfg): usually, the account is only authenticated when
/// connecting. The authentication level is raised to "packet integrity" (each call is signed) unless the machine asks for
/// more (6, "packet privacy", also encrypts them). It is the level Windows itself requires to activate a remote DCOM server since its updates of March 2023
/// (KB5004442): a server that can be activated accepts it. The impersonation level stays the one of the machine, and so do
/// the accounts allowed to call this process back (the "default access permissions" of dcomcnfg): giving no security
/// descriptor would let anyone in, anonymous callers included.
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
    private const int ComRightsExecute = 1 | 2 | 4; // COM_RIGHTS_EXECUTE, _EXECUTE_LOCAL and _EXECUTE_REMOTE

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
            CreateSecurityDescriptor(GetAccessPermissions(defaults?.GetValue("DefaultAccessPermission") as byte[])),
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

    /// <summary>The access permissions of the machine or, when it has none, what COM then allows: this account and the system.</summary>
    private static RawAcl GetAccessPermissions(byte[]? machinePermissions)
    {
        try
        {
            if (machinePermissions != null && new RawSecurityDescriptor(machinePermissions, 0).DiscretionaryAcl is { } permissions)
            {
                return permissions;
            }
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine($"The default DCOM access permissions of the machine cannot be read: {exception.Message}");
        }
        var accounts = new[] { CurrentAccount(), new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null) };
        var defaultPermissions = new RawAcl(GenericAcl.AclRevision, accounts.Length);
        foreach (var account in accounts)
        {
            defaultPermissions.InsertAce(defaultPermissions.Count, new CommonAce(AceFlags.None, AceQualifier.AccessAllowed, ComRightsExecute, account, false, null));
        }
        return defaultPermissions;
    }

    /// <summary>
    /// A security descriptor in the format CoInitializeSecurity requires: absolute (.NET only writes self-relative ones), with
    /// an owner and a group. Never freed: nothing tells that COM copies it.
    /// </summary>
    private static IntPtr CreateSecurityDescriptor(RawAcl permissions)
    {
        var account = CurrentAccount();
        var sid = new byte[account.BinaryLength];
        account.GetBinaryForm(sid, 0);
        var acl = new byte[permissions.BinaryLength];
        permissions.GetBinaryForm(acl, 0);
        var accountPointer = CopyToNative(sid);
        var descriptor = Marshal.AllocHGlobal(Marshal.SizeOf<AbsoluteSecurityDescriptor>());
        Marshal.StructureToPtr(
            new AbsoluteSecurityDescriptor
            {
                Revision = 1,
                Control = (ushort)ControlFlags.DiscretionaryAclPresent,
                Owner = accountPointer,
                Group = accountPointer,
                DiscretionaryAcl = CopyToNative(acl)
            },
            descriptor,
            false
        );
        return descriptor;
    }

    private static SecurityIdentifier CurrentAccount()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return identity.User!;
    }

    private static IntPtr CopyToNative(byte[] bytes)
    {
        var pointer = Marshal.AllocHGlobal(bytes.Length);
        Marshal.Copy(bytes, 0, pointer, bytes.Length);
        return pointer;
    }

    /// <summary>SECURITY_DESCRIPTOR</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct AbsoluteSecurityDescriptor
    {
        public byte Revision;
        public byte Reserved;
        public ushort Control;
        public IntPtr Owner;
        public IntPtr Group;
        public IntPtr SystemAcl;
        public IntPtr DiscretionaryAcl;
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
