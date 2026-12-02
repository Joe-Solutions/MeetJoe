using Android.App;
using Android.Content.PM;
using Android.OS;
using Avalonia;
using Avalonia.Android;
using Avalonia.WebView.Android;
using MeetJoe.App.Controls;
using MeetJoe.App.Services;

namespace MeetJoe.Android;

[Activity(
    Label = "MeetJoe",
    Theme = "@style/Theme.MeetJoe",
    Icon = "@drawable/icon",
    MainLauncher = true,
    ConfigurationChanges = ConfigChanges.Orientation
        | ConfigChanges.ScreenSize
        | ConfigChanges.UiMode
        | ConfigChanges.ScreenLayout
        | ConfigChanges.SmallestScreenSize
        | ConfigChanges.Density)]
public class MainActivity : AvaloniaMainActivity<global::MeetJoe.App.App>
{
    internal static MainActivity? Current { get; private set; }

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        Current = this;
        base.OnCreate(savedInstanceState);
    }

    protected override void OnResume()
    {
        Current = this;
        base.OnResume();
    }

    public override void OnRequestPermissionsResult(int requestCode, string[] permissions, Permission[] grantResults)
    {
        base.OnRequestPermissionsResult(requestCode, permissions, grantResults);
        AndroidMediaPermissions.OnResult(requestCode, grantResults);
    }

    protected override AppBuilder CustomizeAppBuilder(AppBuilder builder)
    {
        Current = this;
        global::MeetJoe.App.App.UpdateServiceFactory = _ => new NullAppUpdateService();
        // Private prefs survive APK updates (NullSessionStore forced re-login every launch).
        global::MeetJoe.App.App.SessionStoreFactory = () => new PrefsSessionStore();

        // Native Android WebView + runtime mic/camera permissions for LiveKit calls/meetings and Music.
        // Replaces WebView.Avalonia.Android (NotImplementedException in ExecuteScriptAsync, no OnPermissionRequest).
        WebViewPlatformHooks.CreateMediaWebView = () => new AndroidMediaWebView();
        WebViewPlatformHooks.RequestOsMediaPermissionAsync = AndroidMediaPermissions.EnsureAsync;

        return base.CustomizeAppBuilder(builder).UseAndroidWebView();
    }
}
