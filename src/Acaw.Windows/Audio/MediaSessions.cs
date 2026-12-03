using Acaw.Core.Hosting;
using Windows.Media.Control;

namespace Acaw.Windows.Audio;

/// <summary>
/// Le port « lecteurs média » de l'hôte, branché sur les contrôles média de Windows (SMTC) : ce que
/// montre le panneau du volume pour YouTube, Spotify, VLC… Les événements arrivent sur des threads
/// de Windows : l'état est donc protégé par un verrou.
/// </summary>
public sealed class MediaSessions : IMediaPort, IDisposable
{
    private readonly GlobalSystemMediaTransportControlsSessionManager _manager;
    private readonly Lock _gate = new();
    private List<GlobalSystemMediaTransportControlsSession> _sessions = [];
    private bool _playing;
    private List<(GlobalSystemMediaTransportControlsSession Session, string? App)> _paused = []; // dernier PauseAll (W3)

    private MediaSessions(GlobalSystemMediaTransportControlsSessionManager manager)
    {
        _manager = manager;
        _manager.SessionsChanged += OnSessionsChanged;
        Refresh();
    }

    public static async Task<MediaSessions> CreateAsync() =>
        new(await GlobalSystemMediaTransportControlsSessionManager.RequestAsync());

    public bool IsPlaying
    {
        get { lock (_gate) return _playing; }
    }

    public event Action<bool>? PlayingChanged;

    public void PauseAll()
    {
        List<GlobalSystemMediaTransportControlsSession> sessions;
        lock (_gate) sessions = [.. _sessions];
        var paused = new List<(GlobalSystemMediaTransportControlsSession, string?)>();
        foreach (var session in sessions.Where(IsSessionPlaying))
        {
            paused.Add((session, AppId(session)));
            _ = session.TryPauseAsync(); // on n'attend pas : la pause se verra par PlaybackInfoChanged
        }
        lock (_gate) _paused = paused;
    }

    // W3 : seulement les lecteurs que PauseAll a arrêtés. D'abord les sessions mêmes : deux onglets du même navigateur ont
    // le même identifiant d'application, et une vidéo arrêtée à la main dans l'autre onglet ne doit pas repartir (revue de
    // W3). Si une session a disparu (onglet rechargé, application relancée), repli sur son application.
    public void ResumePaused()
    {
        List<GlobalSystemMediaTransportControlsSession> sessions;
        List<(GlobalSystemMediaTransportControlsSession Session, string? App)> paused;
        lock (_gate)
        {
            sessions = [.. _sessions];
            paused = _paused;
            _paused = [];
        }
        var lost = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (session, app) in paused)
        {
            if (sessions.Contains(session) || StillAlive(session))
            {
                if (!IsSessionPlaying(session)) TryPlay(session);
            }
            else if (app is not null)
            {
                lost.Add(app);
            }
        }
        foreach (var session in sessions.Where(s => !paused.Any(p => p.Session.Equals(s))))
        {
            if (AppId(session) is { } id && lost.Contains(id) && !IsSessionPlaying(session)) TryPlay(session);
        }
    }

    // Une session fermée lève une erreur quand on l'interroge.
    private static bool StillAlive(GlobalSystemMediaTransportControlsSession session)
    {
        try
        {
            _ = session.SourceAppUserModelId;
            return session.GetPlaybackInfo() is not null;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static void TryPlay(GlobalSystemMediaTransportControlsSession session)
    {
        try
        {
            _ = session.TryPlayAsync(); // on n'attend pas : la reprise se verra par PlaybackInfoChanged
        }
        catch (Exception)
        {
            // l'appli vient de se fermer
        }
    }

    private static string? AppId(GlobalSystemMediaTransportControlsSession session)
    {
        try
        {
            return session.SourceAppUserModelId;
        }
        catch (Exception)
        {
            return null; // l'appli vient de se fermer
        }
    }

    public void Dispose()
    {
        _manager.SessionsChanged -= OnSessionsChanged;
        lock (_gate)
        {
            foreach (var session in _sessions) session.PlaybackInfoChanged -= OnPlaybackInfoChanged;
            _sessions = [];
        }
    }

    private void OnSessionsChanged(GlobalSystemMediaTransportControlsSessionManager sender, SessionsChangedEventArgs args) =>
        Refresh();

    private void OnPlaybackInfoChanged(GlobalSystemMediaTransportControlsSession sender, PlaybackInfoChangedEventArgs args) =>
        Recompute();

    // Une appli ouverte ou fermée : on se réabonne à toutes les sessions.
    private void Refresh()
    {
        lock (_gate)
        {
            foreach (var session in _sessions) session.PlaybackInfoChanged -= OnPlaybackInfoChanged;
            _sessions = [.. _manager.GetSessions()];
            foreach (var session in _sessions) session.PlaybackInfoChanged += OnPlaybackInfoChanged;
        }
        Recompute();
    }

    private void Recompute()
    {
        bool playing;
        lock (_gate)
        {
            playing = _sessions.Any(IsSessionPlaying);
            if (playing == _playing) return;
            _playing = playing;
        }
        PlayingChanged?.Invoke(playing); // hors du verrou : l'abonné peut faire ce qu'il veut
    }

    private static bool IsSessionPlaying(GlobalSystemMediaTransportControlsSession session)
    {
        try
        {
            return session.GetPlaybackInfo()?.PlaybackStatus
                   == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;
        }
        catch (Exception)
        {
            return false; // l'appli vient de se fermer
        }
    }
}
