using AVFoundation;

namespace MeetJoe.iOS;

/// <summary>
/// Requests iOS microphone / camera access via <see cref="AVCaptureDevice"/> before
/// LiveKit calls <c>getUserMedia</c> inside <see cref="IosMediaWebView"/>.
/// </summary>
internal static class IosMediaPermissions
{
    public static async Task<bool> EnsureAsync(string kind)
    {
        var mediaType = kind.Equals("mic", StringComparison.OrdinalIgnoreCase)
            ? AVAuthorizationMediaType.Audio
            : AVAuthorizationMediaType.Video;

        try
        {
            var status = AVCaptureDevice.GetAuthorizationStatus(mediaType);
            if (status == AVAuthorizationStatus.Authorized) return true;
            if (status != AVAuthorizationStatus.NotDetermined) return false;

            return await AVCaptureDevice.RequestAccessForMediaTypeAsync(mediaType);
        }
        catch
        {
            return false;
        }
    }
}
