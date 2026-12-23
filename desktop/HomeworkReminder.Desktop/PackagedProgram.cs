#if INSTALLER_BUILD
using Velopack;

namespace HomeworkReminder.Desktop;

internal static class PackagedProgram
{
    [STAThread]
    private static void Main()
    {
        VelopackApp.Build().SetAutoApplyOnStartup(false).Run();
        var app = new App();
        app.InitializeComponent();
        app.Run();
    }
}
#endif
