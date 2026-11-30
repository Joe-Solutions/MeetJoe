using Android.Content;
using Android.App;
using MeetJoe.App.Services;

namespace MeetJoe.Android;

/// <summary>
/// Persists the OAuth refresh token in app-private SharedPreferences so APK updates
/// keep the user signed in (cleared only on uninstall / clear-data / sign-out).
/// </summary>
internal sealed class PrefsSessionStore : ISessionStore
{
    private const string PrefsName = "meetjoe.session";
    private const string Key = "refresh_token";

    private static ISharedPreferences Prefs =>
        Application.Context.GetSharedPreferences(PrefsName, FileCreationMode.Private)!;

    public string? LoadRefreshToken()
    {
        try
        {
            var value = Prefs.GetString(Key, null);
            return string.IsNullOrEmpty(value) ? null : value;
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
            Prefs.Edit()!.PutString(Key, refreshToken)!.Apply();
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
            Prefs.Edit()!.Remove(Key)!.Apply();
        }
        catch
        {
            // Nothing to clear.
        }
    }
}
