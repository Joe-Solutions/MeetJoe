using Avalonia.Controls;
using Avalonia.iOS;
using Avalonia.Platform;
using Avalonia.Threading;
using CoreGraphics;
using Foundation;
using MeetJoe.App.Controls;
using UIKit;
using WebKit;

namespace MeetJoe.iOS;

/// <summary>
/// Native iOS <see cref="WKWebView"/> host for LiveKit calls/meetings and Music.
/// Replaces <c>WebView.Avalonia.iOS</c> (v11.0.0.1 / net7.0-ios), which uses an
/// <c>async void OnAttachedToVisualTree</c>, encodes JS in <c>ExecuteScriptAsync</c>,
/// lacks the <c>"webview"</c> message handler, and does not grant <c>getUserMedia</c>.
/// </summary>
internal sealed class IosMediaWebView : NativeControlHost, IMediaWebView
{
    private const string MessageHandlerName = "webview";

    private WKWebView? _webView;
    private Bridge? _bridge;

    public IosMediaWebView()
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
            using var nsUrl = new NSUrl(url.AbsoluteUri);
            using var request = new NSUrlRequest(nsUrl);
            _webView.LoadRequest(request);
        }
        catch
        {
            // Ignore transient navigation failures.
        }
    }

    public Task ExecuteScriptAsync(string script)
    {
        if (!Dispatcher.UIThread.CheckAccess())
            return Dispatcher.UIThread.InvokeAsync(() => ExecuteScriptAsync(script));
        if (_webView is null) return Task.CompletedTask;

        try
        {
            _webView.EvaluateJavaScript(script, null);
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
            try
            {
                using var blank = new NSUrl("about:blank");
                using var req = new NSUrlRequest(blank);
                web.LoadRequest(req);
            }
            catch { /* ignore */ }
        });

        // Give WebKit a moment to release camera/mic tracks before disposing.
        await Task.Delay(150);

        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            try { web.Configuration.UserContentController.RemoveScriptMessageHandler(MessageHandlerName); }
            catch { /* ignore */ }
            try { web.NavigationDelegate = null; } catch { /* ignore */ }
            try { web.UIDelegate = null; } catch { /* ignore */ }
            try { web.Dispose(); } catch { /* ignore */ }
            try { bridge?.Dispose(); } catch { /* ignore */ }
        });
    }

    protected override IPlatformHandle CreateNativeControlCore(IPlatformHandle parent) =>
        _webView is not null
            ? new UIViewControlHandle(_webView)
            : base.CreateNativeControlCore(parent);

    protected override void DestroyNativeControlCore(IPlatformHandle control)
    {
        // Owned by ShutdownAsync so Minimize ↔ Expand re-attaches without tearing down the live call.
        if (control is UIViewControlHandle ui && ReferenceEquals(ui.View, _webView))
            return;
        base.DestroyNativeControlCore(control);
    }

    private void CreateWebView()
    {
        var config = new WKWebViewConfiguration
        {
            AllowsInlineMediaPlayback = true,
            MediaTypesRequiringUserActionForPlayback = WKAudiovisualMediaTypes.None,
        };

        _bridge = new Bridge(this);
        config.UserContentController.AddScriptMessageHandler(_bridge, MessageHandlerName);

        var web = new WKWebView(new CGRect(0, 0, 320, 240), config)
        {
            Opaque = false,
            BackgroundColor = UIColor.Clear,
            AutosizesSubviews = true,
            NavigationDelegate = _bridge,
            UIDelegate = _bridge,
        };
        web.ScrollView.BackgroundColor = UIColor.Clear;

        _webView = web;
    }

    private void RaiseMessage(string message) => MessageReceived?.Invoke(message);
    private void RaiseNavigationCompleted() => NavigationCompleted?.Invoke();

    private sealed class Bridge : NSObject, IWKScriptMessageHandler, IWKNavigationDelegate, IWKUIDelegate
    {
        private readonly WeakReference<IosMediaWebView> _owner;

        public Bridge(IosMediaWebView owner) => _owner = new WeakReference<IosMediaWebView>(owner);

        public void DidReceiveScriptMessage(WKUserContentController userContentController, WKScriptMessage message)
        {
            try
            {
                if (!_owner.TryGetTarget(out var owner)) return;
                var text = message.Body?.ToString();
                if (!string.IsNullOrEmpty(text))
                    owner.RaiseMessage(text);
            }
            catch
            {
                // Never unwind managed exceptions into WebKit.
            }
        }

        [Export("webView:didFinishNavigation:")]
        public void DidFinishNavigation(WKWebView webView, WKNavigation navigation)
        {
            try
            {
                if (_owner.TryGetTarget(out var owner))
                    owner.RaiseNavigationCompleted();
            }
            catch
            {
                // Never unwind managed exceptions into WebKit.
            }
        }

        [Export("webView:decidePolicyForNavigationAction:decisionHandler:")]
        public void DecidePolicy(
            WKWebView webView,
            WKNavigationAction navigationAction,
            Action<WKNavigationActionPolicy> decisionHandler)
        {
            try
            {
                var url = navigationAction.Request?.Url?.AbsoluteString;
                if (url is not null
                    && url.Contains("#meetjoe-leave", StringComparison.OrdinalIgnoreCase))
                {
                    if (_owner.TryGetTarget(out var owner))
                        owner.RaiseMessage("leave");
                    decisionHandler(WKNavigationActionPolicy.Cancel);
                    return;
                }

                decisionHandler(WKNavigationActionPolicy.Allow);
            }
            catch
            {
                try { decisionHandler(WKNavigationActionPolicy.Allow); } catch { /* ignore */ }
            }
        }

        [Export("webView:requestMediaCapturePermissionForOrigin:initiatedByFrame:type:decisionHandler:")]
        public void RequestMediaCapturePermission(
            WKWebView webView,
            WKSecurityOrigin origin,
            WKFrameInfo frame,
            WKMediaCaptureType type,
            Action<WKPermissionDecision> decisionHandler)
        {
            // OS mic/camera permission was already requested via IosMediaPermissions.
            try { decisionHandler(WKPermissionDecision.Grant); }
            catch { /* ignore */ }
        }
    }
}
