using Foundation;
using MeetJoe.App.Services;
using Security;

namespace MeetJoe.iOS;

/// <summary>
/// Persists the OAuth refresh token in the iOS Keychain so TestFlight / App Store
/// updates keep the user signed in (same team + bundle id).
/// </summary>
internal sealed class KeychainSessionStore : ISessionStore
{
    private const string Service = "com.joesolutions.meetjoe";
    private const string Account = "refresh-token";

    public string? LoadRefreshToken()
    {
        try
        {
            var match = SecKeyChain.QueryAsRecord(Query(), out var status);
            if (status != SecStatusCode.Success || match?.ValueData is null)
                return null;
            return match.ValueData.ToString(NSStringEncoding.UTF8);
        }
        catch
        {
            return null;
        }
    }

    public void SaveRefreshToken(string refreshToken)
    {
        try
        {
            Clear();
            var record = Query();
            record.ValueData = NSData.FromString(refreshToken, NSStringEncoding.UTF8);
            record.Accessible = SecAccessible.AfterFirstUnlockThisDeviceOnly;
            SecKeyChain.Add(record);
        }
        catch
        {
            // Not saved: the user signs in again next launch.
        }
    }

    public void Clear()
    {
        try
        {
            SecKeyChain.Remove(Query());
        }
        catch
        {
            // Nothing to clear.
        }
    }

    private static SecRecord Query() => new(SecKind.GenericPassword)
    {
        Service = Service,
        Account = Account,
    };
}
