using System.Text;
using PS4Trophy.App.Bridge;

namespace PS4Trophy.App;

internal static class Program
{
    [STAThread]
    static void Main()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        ApplicationConfiguration.Initialize();

        string appDataRoot = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "PS4Trophy");
        Directory.CreateDirectory(appDataRoot);

        using var bridge = new WebBridge(appDataRoot);
        using var mainWindow = new MainWindow(bridge);
        Application.Run(mainWindow);
    }
}
