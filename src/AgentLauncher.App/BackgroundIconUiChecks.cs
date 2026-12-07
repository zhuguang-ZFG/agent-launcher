#if INTEGRATION_TESTS
using System.Reflection;
using System.Runtime.InteropServices;
using AgentLauncher.Windows;

namespace AgentLauncher.App;

public partial class MainWindow
{
    private void RecordBackgroundIconFailureForChecks(string folder)
    {
        var data = backgroundIcon is null ? null : typeof(BackgroundIcon).GetField("data", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(backgroundIcon);
        var fields = data?.GetType().GetFields().ToDictionary(field => field.Name, field =>
        {
            var value = field.GetValue(data);
            return value is IntPtr pointer ? (object)pointer.ToInt64() : value;
        });
        Store.Save(System.IO.Path.Combine(folder, "tray-failure.json"), new
        {
            Window = WindowDiagnosticsForChecks(), ActualHandle = windowHandle.ToInt64(),
            StructureSize = data is null ? 0 : Marshal.SizeOf(data), Fields = fields
        });
    }
}
#endif
