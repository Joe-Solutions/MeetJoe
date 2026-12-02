using Android.App;
using Android.Views;
using Android.Webkit;
using Avalonia.Android;
using Avalonia.Controls;
using Avalonia.Platform;
using Avalonia.Threading;
using Java.Interop;
using MeetJoe.App.Controls;

namespace MeetJoe.Android;

/// <summary>
/// Native Android <see cref="global::Android.Webkit.WebView"/> host for LiveKit calls/meetings and Music.
/// Replaces <c>WebView.Avalonia.Android</c> (v11.0.0.1), whose <c>ExecuteScriptAsync</c> throws
/// <see cref="NotImplementedException"/> and whose <c>WebChromeClient</c> denies <c>getUserMedia</c>.
/// </summary>
internal sealed class AndroidMediaWebView : NativeControlHost, IMediaWebView
{
    private const string JsBridgeName = "external";

    private global::Android.Webkit.WebView? _webView;
    private JsBridge? _bridge;

    public AndroidMediaWebView()
    {
        MinWidth = 160;
        MinHeight = 120;
        CreateWebView();
    }

    public Control View => this;

    public event Action<string>? MessageReceived;
    public event Action? NavigationCompleted;

    public void Navigate(Uri url)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => Navigate(url));
            return;
        }

        if (_webView is null) return;
        try
        {
            _webView.LoadUrl(url.AbsoluteUri);
        }
        catch
        {
            // Ignore transient navigation errors.
        }
    }

    public Task ExecuteScriptAsync(string script)
    {
        if (!Dispatcher.UIThread.CheckAccess())
            return Dispatcher.UIThread.InvokeAsync(() => ExecuteScriptAsync(script));
        if (_webView is null) return Task.CompletedTask;

        try
        {
            _webView.EvaluateJavascript(script, null);
        }
        catch
        {
            // Best-effort — page may not be ready or may be tearing down.
        }

        return Task.CompletedTask;
    }

    public async Task ShutdownAsync()
    {
        var web = _webView;
        var bridge = _bridge;
        _webView = null;
        _bridge = null;
        if (web is null) return;

        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            try { web.StopLoading(); } catch { /* ignore */ }
            try { web.LoadUrl("about:blank"); } catch { /* ignore */ }
        });

        // Give Chromium a moment to release camera/mic tracks before destroying.
        await Task.Delay(150);

        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            try { web.RemoveJavascriptInterface(JsBridgeName); } catch { /* ignore */ }
            try { web.SetWebChromeClient(null); } catch { /* ignore */ }
            try { web.SetWebViewClient(new WebViewClient()); } catch { /* ignore */ }
            try { web.Destroy(); } catch { /* ignore */ }
            try { web.Dispose(); } catch { /* ignore */ }
            try { bridge?.Dispose(); } catch { /* ignore */ }
        });
    }

    protected override IPlatformHandle CreateNativeControlCore(IPlatformHandle parent) =>
        _webView is not null
            ? new AndroidViewControlHandle(_webView)
            : base.CreateNativeControlCore(parent);

    protected override void DestroyNativeControlCore(IPlatformHandle control)
    {
        // Owned by ShutdownAsync so Minimize ↔ Expand re-attaches without tearing down the live call.
        if (control is AndroidViewControlHandle av && ReferenceEquals(av.View, _webView))
            return;
        base.DestroyNativeControlCore(control);
    }

    private void CreateWebView()
    {
        var context = MainActivity.Current ?? Application.Context;
        var web = new global::Android.Webkit.WebView(context)
        {
            LayoutParameters = new ViewGroup.LayoutParams(
                ViewGroup.LayoutParams.MatchParent,
                ViewGroup.LayoutParams.MatchParent),
        };
        web.SetBackgroundColor(global::Android.Graphics.Color.Transparent);

        var settings = web.Settings;
        settings.JavaScriptEnabled = true;
        settings.DomStorageEnabled = true;
        settings.DatabaseEnabled = true;
        settings.MediaPlaybackRequiresUserGesture = false;
        settings.MixedContentMode = MixedContentHandling.CompatibilityMode;

        _bridge = new JsBridge(this);
        web.AddJavascriptInterface(_bridge, JsBridgeName);
        web.SetWebChromeClient(new MediaWebChromeClient());
        web.SetWebViewClient(new MediaWebViewClient(this));

        _webView = web;
    }

    private void RaiseMessage(string message) => MessageReceived?.Invoke(message);
    private void RaiseNavigationCompleted() => NavigationCompleted?.Invoke();

    private sealed class JsBridge : Java.Lang.Object
    {
        private readonly WeakReference<AndroidMediaWebView> _owner;

        public JsBridge(AndroidMediaWebView owner) => _owner = new WeakReference<AndroidMediaWebView>(owner);

        // Matches meet/index.html: window.external.sendMessage(msg)
        [JavascriptInterface]
        [Export("sendMessage")]
        public void SendMessage(string? message)
        {
            try
            {
                if (string.IsNullOrEmpty(message)) return;
                if (_owner.TryGetTarget(out var owner))
                    owner.RaiseMessage(message);
            }
            catch
            {
                // Never unwind managed exceptions into Chromium.
            }
        }
    }

    private sealed class MediaWebChromeClient : WebChromeClient
    {
        public override void OnPermissionRequest(PermissionRequest? request)
        {
            if (request is null) return;
            try
            {
                var resources = request.GetResources();
                if (resources is { Length: > 0 })
                    request.Grant(resources);
                else
                    request.Deny();
            }
            catch
            {
                try { request.Deny(); } catch { /* ignore */ }
            }
        }
    }

    private sealed class MediaWebViewClient : WebViewClient
    {
        private readonly WeakReference<AndroidMediaWebView> _owner;

        public MediaWebViewClient(AndroidMediaWebView owner) => _owner = new WeakReference<AndroidMediaWebView>(owner);

        public override void OnPageFinished(global::Android.Webkit.WebView? view, string? url)
        {
            base.OnPageFinished(view, url);
            try
            {
                if (_owner.TryGetTarget(out var owner))
                    owner.RaiseNavigationCompleted();
            }
            catch
            {
                // Never unwind into WebViewClient.
            }
        }

        public override bool ShouldOverrideUrlLoading(
            global::Android.Webkit.WebView? view,
            IWebResourceRequest? request)
        {
            var url = request?.Url?.ToString();
            if (url is not null && url.Contains("#meetjoe-leave", StringComparison.OrdinalIgnoreCase))
            {
                if (_owner.TryGetTarget(out var owner))
                    owner.RaiseMessage("leave");
                return true;
            }

            return false;
        }
    }
}
