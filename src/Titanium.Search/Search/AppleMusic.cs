using Windows.Media.Control;

namespace Foldwell.Search;

internal static class AppleMusic
{
    internal static async Task<ToolResult> Execute(MediaAction action)
    {
        var manager = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync();
        var session = manager.GetSessions().FirstOrDefault(session => WindowsCatalog.IsAppleMusic(session.SourceAppUserModelId));
        if (session is null)
            return new(false, "Open Apple Music and start playback to make its media session available.", true);
        if (action == MediaAction.NowPlaying)
        {
            var track = await session.TryGetMediaPropertiesAsync();
            return string.IsNullOrWhiteSpace(track?.Title)
                ? new(false, "Apple Music has no track to show.", true)
                : new(true, string.Join(" · ", new[] { track.Title, track.Artist }.Where(text => !string.IsNullOrWhiteSpace(text))), true);
        }
        var success = action switch
        {
            MediaAction.Play => await session.TryPlayAsync(),
            MediaAction.Pause => await session.TryPauseAsync(),
            MediaAction.Next => await session.TrySkipNextAsync(),
            MediaAction.Previous => await session.TrySkipPreviousAsync(),
            MediaAction.Shuffle when session.GetPlaybackInfo()?.Controls.IsShuffleEnabled == true =>
                await session.TryChangeShuffleActiveAsync(true),
            _ => false
        };
        return success ? new(true) : new(false, "The Apple Music session did not accept this command.", true);
    }
}
