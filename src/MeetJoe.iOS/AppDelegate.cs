using Foundation;
using Avalonia;
using Avalonia.iOS;
using Avalonia.WebView.iOS;
using MeetJoe.App.Controls;
using MeetJoe.App.Services;

namespace MeetJoe.iOS;

[Register("AppDelegate")]
public partial class AppDelegate : AvaloniaAppDelegate<global::MeetJoe.App.App>
{
    protected override AppBuilder CustomizeAppBuilder(AppBuilder builder)
    {
        global::MeetJoe.App.App.UpdateServiceFactory = _ => new NullAppUpdateService();
        // Keychain survives TestFlight / App Store updates (NullSessionStore forced re-login every launch).
        global::MeetJoe.App.App.SessionStoreFactory = () => new KeychainSessionStore();

        // Native WKWebView + AVFoundation permissions for LiveKit calls/meetings and Music.
        // Replaces WebView.Avalonia.iOS (async void attach crash, broken ExecuteScriptAsync, no getUserMedia grant).
        WebViewPlatformHooks.CreateMediaWebView = () => new IosMediaWebView();
        WebViewPlatformHooks.RequestOsMediaPermissionAsync = IosMediaPermissions.EnsureAsync;

        return base.CustomizeAppBuilder(builder).UseIosWebView();
    }
}
