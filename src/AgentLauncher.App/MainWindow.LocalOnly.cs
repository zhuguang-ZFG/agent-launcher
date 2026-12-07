using System.IO;
using AgentLauncher.Core;

namespace AgentLauncher.App;

public partial class MainWindow
{
    private const string LocalOnlyMessage=ExecutionSupport.LocalOnlyMessage;
    private static bool IsRemoteSlot(Slot slot)=>slot.RemoteHostId is not null;
    private static bool IsRemotePlan(LaunchItem plan)=>plan.Command.Adapter=="remote";
    private static void RequireLocalSlot(Slot slot)
    {
        if(IsRemoteSlot(slot))throw new IOException(LocalOnlyMessage);
    }
}
