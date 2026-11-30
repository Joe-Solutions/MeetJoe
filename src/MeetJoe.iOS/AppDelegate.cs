using Foundation;
using Avalonia;
using Avalonia.iOS;
using Avalonia.WebView.iOS;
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

        // WKWebView for Music + LiveKit. Without UseIosWebView, LibraryMediaWebView has no iOS backend.
        return base.CustomizeAppBuilder(builder).UseIosWebView();
    }
}
