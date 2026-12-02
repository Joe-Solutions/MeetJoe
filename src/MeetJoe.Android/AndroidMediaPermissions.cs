using Android;
using Android.Content.PM;
using AndroidX.Core.App;
using AndroidX.Core.Content;

namespace MeetJoe.Android;

/// <summary>
/// Requests Android runtime <c>RECORD_AUDIO</c> / <c>CAMERA</c> permissions before
/// LiveKit calls <c>getUserMedia</c> inside <see cref="AndroidMediaWebView"/>.
/// </summary>
internal static class AndroidMediaPermissions
{
    internal const int RequestCode = 4401;

    private static readonly object Gate = new();
    private static TaskCompletionSource<bool>? _pending;

    public static Task<bool> EnsureAsync(string kind)
    {
        var activity = MainActivity.Current;
        if (activity is null) return Task.FromResult(false);

        var permission = kind.Equals("mic", StringComparison.OrdinalIgnoreCase)
            ? Manifest.Permission.RecordAudio
            : Manifest.Permission.Camera;

        try
        {
            if (ContextCompat.CheckSelfPermission(activity, permission) == Permission.Granted)
                return Task.FromResult(true);

            TaskCompletionSource<bool> tcs;
            lock (Gate)
            {
                if (_pending is not null && !_pending.Task.IsCompleted)
                    return _pending.Task;

                tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                _pending = tcs;
            }

            activity.RunOnUiThread(() =>
            {
                try
                {
                    ActivityCompat.RequestPermissions(activity, [permission], RequestCode);
                }
                catch
                {
                    Resolve(false);
                }
            });

            return tcs.Task;
        }
        catch
        {
            return Task.FromResult(false);
        }
    }

    internal static void OnResult(int requestCode, Permission[] grantResults)
    {
        if (requestCode != RequestCode) return;
        var granted = grantResults.Length > 0 && grantResults[0] == Permission.Granted;
        Resolve(granted);
    }

    private static void Resolve(bool granted)
    {
        TaskCompletionSource<bool>? tcs;
        lock (Gate)
        {
            tcs = _pending;
            _pending = null;
        }

        tcs?.TrySetResult(granted);
    }
}
