namespace VolumeBooster.Core;

public static class WindowsSupport
{
    // Minimum build for AUDIOCLIENT_PROCESS_LOOPBACK_PARAMS.
    public const int MinimumBuild = 20348;
    public static bool SupportsProcessLoopback(int build) => build >= MinimumBuild;
    public static string Requirement => $"앱별 오디오 캡처에는 Windows 빌드 {MinimumBuild} 이상이 필요합니다.";

    // Probe the actual COM interface without changing any application's routing.
    internal static string? RoutingIssue(Action connect)
    {
        try
        {
            connect();
            return null;
        }
        catch (Exception e) when (e is System.Runtime.InteropServices.COMException
                                  or ArgumentException or InvalidCastException or NotSupportedException or UnauthorizedAccessException)
        {
            return $"Windows 앱별 출력 제어 기능에 연결할 수 없어 증폭을 시작하지 않았습니다 (0x{e.HResult:X8}). Windows 볼륨 믹서에서 출력 장치를 확인하세요.";
        }
    }
}
