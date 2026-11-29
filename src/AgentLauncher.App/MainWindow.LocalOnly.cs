using System.IO;
using AgentLauncher.Core;

namespace AgentLauncher.App;

public partial class MainWindow
{
    private const string LocalOnlyMessage=ExecutionSupport.LocalOnlyMessage;
    private static bool IsRemoteSlot(Slot slot)=>slot.RemoteHostId is not null;
    private static bool IsRemotePlan(LaunchItem plan)=>plan.RemoteExecution is not null||plan.Command.Adapter=="remote";
    private static void RequireLocalSlot(Slot slot)
    {
        if(IsRemoteSlot(slot))throw new IOException(LocalOnlyMessage);
    }
    // Read-only lookup for old records; opening the UI never migrates or removes a remote configuration.
    private RemoteHost? RemoteHostForSlot(Slot slot)=>slot.RemoteHostId is {} id?config.RemoteHosts.FirstOrDefault(host=>host.Id==id):null;
}
