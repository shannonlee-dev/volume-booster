using VolumeBooster.Core;
using VolumeBooster.Core.Interop;

namespace VolumeBooster;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        ApplicationConfiguration.Initialize();

        if (!WindowsSupport.SupportsProcessLoopback(Environment.OSVersion.Version.Build))
        {
            MessageBox.Show(WindowsSupport.Requirement, "Volume Booster", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return 1;
        }

        if (args.Contains("--reset", StringComparer.OrdinalIgnoreCase)) return Reset();

        using var singleInstance = new Mutex(true, "VolumeBooster.SingleInstance", out bool isFirst);
        if (!isFirst)
        {
            MessageBox.Show("이미 실행 중입니다. 작업 표시줄 트레이 아이콘을 확인하세요.", "Volume Booster", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return 0;
        }

        var settings = SettingsStore.Load(SettingsStore.DefaultPath);
        using var engine = new BoostEngine(settings, new RoutedLedger(RoutedLedger.DefaultPath));

        // Boosted apps are parked on a muted device; always try to put them back.
        AppDomain.CurrentDomain.UnhandledException += (_, _) => engine.Dispose();

        using var form = new MainForm(settings, engine, startHidden: args.Contains("--minimized", StringComparer.OrdinalIgnoreCase));
        engine.Start();
        Application.Run(form);
        return 0;
    }

    /// <summary>Last resort after a crash: clear every app's remembered output device.</summary>
    private static int Reset()
    {
        var answer = MessageBox.Show(
            "모든 앱의 '앱별 출력 장치' 설정을 Windows 기본값으로 되돌립니다.\n(직접 지정해 둔 앱별 출력 장치도 함께 초기화됩니다.)\n\n계속할까요?",
            "Volume Booster 초기화", MessageBoxButtons.OKCancel, MessageBoxIcon.Warning);
        if (answer != DialogResult.OK) return 0;

        try
        {
            Task.Run(AudioPolicy.ClearAll).GetAwaiter().GetResult();
        }
        catch (Exception e)
        {
            MessageBox.Show($"초기화하지 못했습니다 (0x{e.HResult:X8}). Windows 볼륨 믹서에서 출력 장치를 확인하세요.",
                "Volume Booster", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return 1;
        }
        try
        {
            File.Delete(RoutedLedger.DefaultPath);
        }
        catch (IOException)
        {
        }
        MessageBox.Show("초기화했습니다.", "Volume Booster", MessageBoxButtons.OK, MessageBoxIcon.Information);
        return 0;
    }
}
