using VoiceInput.Tray;

namespace VoiceInput;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        string? explicitConfigPath = ParseConfigArg(args);

        using var singleInstance = new SingleInstanceGuard();
        if (!singleInstance.IsPrimaryInstance)
        {
            return 0;
        }

        string configPath;
        AppConfig config;
        try
        {
            configPath = AppConfig.LocateConfigPath(explicitConfigPath);
            config = AppConfig.Load(configPath);
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                $"Failed to load voice-input configuration:\n{ex.Message}",
                "Voice Input",
                MessageBoxButtons.OK,
                MessageBoxIcon.Error);
            return 1;
        }

        using var logger = new AppLogger(config.Logging.Level, config.Logging.Dir);
        logger.Info("Program", $"Voice Input front-end starting (PID={Environment.ProcessId}, config='{configPath}').");

        ApplicationConfiguration.Initialize();
        using var trayContext = new TrayApplicationContext(config, logger);
        Application.Run(trayContext);

        logger.Info("Program", "Voice Input front-end exited cleanly.");
        return 0;
    }

    private static string? ParseConfigArg(string[] args)
    {
        for (int i = 0; i < args.Length; i++)
        {
            if (string.Equals(args[i], "--config", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                return args[i + 1];
            }
        }
        return null;
    }
}
