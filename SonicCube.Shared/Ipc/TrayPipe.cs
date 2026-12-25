using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;

namespace SonicCube.Shared.Ipc;

/// <summary>
/// The pipe between Tray and Panel. All programs on the PC share one list of pipe names, so the name
/// differs per user and session, and the Panel checks who created the pipe before using it.
/// </summary>
[SupportedOSPlatform("windows")]
public static class TrayPipe
{
    /// <summary>Per session like the Tray's mutex: a user signed in twice has one Tray in each session.</summary>
    public static string Name { get; } = BuildName();

    /// <summary>Creates the Tray's end. Only the current user may connect.</summary>
    public static NamedPipeServerStream CreateServer(string name)
    {
        using var identity = WindowsIdentity.GetCurrent();
        var user = identity.User!;
        var security = new PipeSecurity();
        // An elevated Tray would otherwise create a pipe owned by the Administrators group,
        // which a Panel running without elevation does not accept.
        security.SetOwner(user);
        security.AddAccessRule(new PipeAccessRule(user, PipeAccessRights.FullControl, AccessControlType.Allow));
        return NamedPipeServerStreamAcl.Create(
            name,
            PipeDirection.InOut,
            maxNumberOfServerInstances: 1,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous,
            inBufferSize: IpcFraming.MaxMessageBytes + 2,
            outBufferSize: IpcFraming.MaxMessageBytes + 2,
            security);
    }

    /// <summary>
    /// Whether the current user created the pipe at the other end. Windows does not let another
    /// (non-administrator) user create a pipe in this user's name.
    /// </summary>
    public static bool IsOwnedByCurrentUser(NamedPipeClientStream pipe)
    {
        using var identity = WindowsIdentity.GetCurrent();
        var owner = pipe.GetAccessControl().GetOwner(typeof(SecurityIdentifier));
        // identity.Owner differs from the user only when elevated: it is then the default owner
        // of everything this process creates.
        return owner is not null && (owner.Equals(identity.User) || owner.Equals(identity.Owner));
    }

    private static string BuildName()
    {
        using var identity = WindowsIdentity.GetCurrent();
        using var process = Process.GetCurrentProcess();
        return $"SonicCubePanel.IPC.{identity.User!.Value}.{process.SessionId}";
    }
}
