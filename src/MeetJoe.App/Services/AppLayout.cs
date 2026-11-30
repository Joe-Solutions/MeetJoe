namespace MeetJoe.App.Services;

/// <summary>Host/layout helpers shared by Shell and section views.</summary>
public static class AppLayout
{
    /// <summary>True when running under the Avalonia iOS/Android single-view host.</summary>
    public static bool IsMobileHost =>
        OperatingSystem.IsIOS() || OperatingSystem.IsAndroid();

    /// <summary>Width (DIP) at or below which master-detail stacks and the rail becomes bottom tabs.</summary>
    public const double CompactWidth = 720;
}
