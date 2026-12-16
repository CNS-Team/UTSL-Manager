using System.IO.Pipes;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Pigeon.Manager.Host;

static class ManagedShutdownChannel
{
    public static async Task RequestAsync(string pipeName, ProcessIdentity identity, bool saveWorlds, CancellationToken cancellationToken)
    {
        using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        await pipe.ConnectAsync(cancellationToken);
        if (!GetNamedPipeServerProcessId(pipe.SafePipeHandle, out uint pid) ||
            pid != identity.Pid || !identity.IsCurrent())
            throw new IOException("MANAGED_SHUTDOWN_PEER_CHANGED：所属进程身份不匹配");
        byte[] message = { saveWorlds ? (byte)2 : (byte)1 };
        await pipe.WriteAsync(message, cancellationToken);
        if (await pipe.ReadAsync(message, cancellationToken) != 1 || message[0] != 1)
            throw new IOException("MANAGED_SHUTDOWN_NOT_ACCEPTED：服务端未接受退出请求");
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint pid);
}
