using Acaw.Core.Ears;

namespace Acaw.Core.Switching;

/// <summary>
/// Les règles de bascule de l'ADR-0003, sans aucune dépendance à Windows.
/// On lui envoie des événements, elle renvoie les commandes à exécuter. Elle n'est pas thread-safe :
/// l'hôte doit lui envoyer les événements un par un, depuis un seul thread (ADR-0002).
/// </summary>
/// <remarks>
/// Règle M (mode manuel, case « Bascule automatique » décochée) : la machine suit toujours la lecture, mais ne
/// prend ni ne rend jamais les AirPods d'elle-même ; seuls <see cref="TakeRequested"/> et
/// <see cref="ReleaseRequested"/> les déplacent. Voir la mise à jour du 2026-11-28 de l'ADR-0003.
/// </remarks>
public sealed class SwitchStateMachine(SwitchOptions options, TimeProvider time, bool automatic = true, bool pauseOnRemoval = true)
{
    private static readonly SwitchCommand[] None = [];

    private bool _automatic = automatic;   // case « Bascule automatique » cochée (sinon règle M)
    private bool _playing;
    private DateTimeOffset? _lastSeen;     // dernière annonce BLE des AirPods
    private DateTimeOffset? _releaseAt;    // relâche programmée (R2, R3)
    private DateTimeOffset _waitUntil;     // fin de l'attente en Switching / Releasing
    private DateTimeOffset _lostAt;        // moment de la perte (R5)
    private TimeSpan _idleDelay = options.SilenceDelay; // délai de relâche à appliquer à la connexion si rien ne joue
    private bool _retakeAfterRelease;      // une nouvelle lecture a démarré pendant la relâche
    private bool _held;                    // amenés à la main : on les garde jusqu'au prochain changement de lecture
    private bool _muted;                   // haut-parleurs coupés par nous (R7)
    private DateTimeOffset _mutedAt;
    private DateTimeOffset? _unmuteAt;     // AirPods arrivés : rétablissement programmé
    private bool? _link;                   // liaison radio : établie, coupée, ou null si illisible (bascule suivie)
    private DateTimeOffset _linkClock;     // depuis quand on attend la liaison (début de bascule, ou sa coupure)
    private bool _linkCameUp;              // la liaison s'est établie pendant cette bascule
    private bool _linkLost;                // … puis s'est coupée : la bascule a échoué
    private DateTimeOffset? _startedAt;    // dernier démarrage d'ACAW ou sortie de veille (Started)
    private DateTimeOffset? _linkReleaseAt; // liaison radio non demandée dans la fenêtre de démarrage : coupure prévue
    private bool _pauseOnRemoval = pauseOnRemoval; // case « Pause au retrait d'un écouteur »
    private int? _ears;                    // écouteurs portés (0, 1, 2), null si inconnu (pas de service)
    private int? _earPausedFrom;           // pause due aux oreilles : nombre d'écouteurs portés avant le retrait
    private DateTimeOffset _earPausedAt;

    public SwitchState State { get; private set; } = SwitchState.Away;

    /// <summary>true si la bascule automatique est active ; false en mode manuel (règle M).</summary>
    public bool Automatic => _automatic;

    public IReadOnlyList<SwitchCommand> Handle(SwitchEvent e)
    {
        var commands = e switch
        {
            PlaybackStarted => OnPlaybackStarted(),
            PlaybackPaused => OnPlaybackStopped(options.PauseDelay),
            SilenceDetected => OnPlaybackStopped(options.SilenceDelay),
            ReleaseRequested => OnReleaseRequested(),
            TakeRequested => OnTakeRequested(),
            EndpointConnected => OnConnected(),
            EndpointDisconnected => OnDisconnected(),
            AirPodsSeen => OnAirPodsSeen(),
            RadioLinkUp => OnLink(true),
            RadioLinkDown => OnLink(false),
            RadioLinkUnknown => OnLink(null),
            Tick => OnTick(),
            Started => OnStarted(),
            AutomaticChanged(var on) => OnAutomaticChanged(on),
            EarsChanged(var reading) => OnEarsChanged(reading),
            PauseOnRemovalChanged(var on) => OnPauseOnRemovalChanged(on),
            _ => None,
        };
        return ShouldUnmute() ? [.. commands, SwitchCommand.UnmuteSpeakers] : commands;
    }

    private DateTimeOffset Now => time.GetUtcNow();

    private bool AirPodsAwake => _lastSeen is { } seen && Now - seen <= options.AwakeWindow;

    // R1 : prendre les AirPods au démarrage d'une lecture.
    private IReadOnlyList<SwitchCommand> OnPlaybackStarted()
    {
        if (_playing) return None; // pas une nouvelle lecture : rien à décider (R5)
        _playing = true;
        // La lecture a repris (écouteur remis, ou relancée à la main) : plus rien à reprendre. Sauf l'écho d'un lecteur
        // juste après la pause (Apple Music dit « lecture » 60 ms, puis « pause ») : ce n'est pas une relance.
        if (Now - _earPausedAt > options.EarPauseEcho) _earPausedFrom = null;
        // Règle M : en manuel, un « Amener » reste voulu quoi que fasse la lecture.
        if (_automatic) _held = false;
        _releaseAt = null;         // une reprise annule la relâche programmée
        _idleDelay = options.SilenceDelay;

        // R7 : les AirPods sont déjà en route (« Amener sur ce PC » sans rien qui jouait) : le son ne doit pas
        // sortir des haut-parleurs en attendant.
        if (State == SwitchState.Switching) return MuteIfPlaying() ? [SwitchCommand.MuteSpeakers] : None;

        // Règle M : en mode manuel, la lecture est suivie mais ne fait jamais venir les AirPods.
        if (!_automatic) return None;

        if (State == SwitchState.Releasing)
        {
            // La déconnexion est déjà partie et ne s'annule pas : on reprendra les AirPods dès qu'elle sera confirmée.
            _retakeAfterRelease = true;
            return None;
        }
        return TakeIfPossible();
    }

    // R1 : ailleurs (ou perdus depuis le cooldown, R5) et éveillés → on les fait venir.
    private IReadOnlyList<SwitchCommand> TakeIfPossible()
    {
        bool canTake = State == SwitchState.Away
                    || (State == SwitchState.Lost && Now - _lostAt >= options.Cooldown);
        if (!canTake || !AirPodsAwake) return None;
        return StartSwitching();
    }

    // R2 et R3 : programmer la relâche. Une pause explicite a un délai plus court qu'un silence,
    // et un silence qui suit une pause ne doit pas repousser la relâche déjà prévue.
    // Si les AirPods ne sont pas encore connectés, on retient le délai pour l'appliquer à la connexion.
    private IReadOnlyList<SwitchCommand> OnPlaybackStopped(TimeSpan delay)
    {
        _playing = false;
        // R8 : cette pause vient du retrait d'un écouteur, pas de l'utilisateur. Les AirPods restent sur le PC sans
        // limite de temps, jusqu'à ce que l'écouteur soit remis (reprise) ou rangé (R9) (choix de Romsy, 2026-12-03).
        if (EarPauseHolding)
        {
            _releaseAt = null;
            return None;
        }
        if (delay < _idleDelay) _idleDelay = delay;
        // Règle M : en mode manuel, ni pause ni silence ne rendent les AirPods, et un « Amener » demandé pendant
        // une relâche reste voulu.
        if (!_automatic) return None;
        _held = false;
        _retakeAfterRelease = false;
        if (State == SwitchState.OnWindows)
        {
            var at = Now + delay;
            if (_releaseAt is null || at < _releaseAt) _releaseAt = at;
        }
        return None;
    }

    // R4 : relâche immédiate, en mettant d'abord le PC en pause pour ne pas basculer sur les haut-parleurs.
    private IReadOnlyList<SwitchCommand> OnReleaseRequested()
    {
        if (State is not (SwitchState.OnWindows or SwitchState.Switching)) return None;
        _earPausedFrom = null;
        var commands = _playing
            ? new[] { SwitchCommand.PauseMedia, SwitchCommand.Disconnect }
            : [SwitchCommand.Disconnect];
        _held = false;
        if (State == SwitchState.Switching)
        {
            // Les AirPods ne sont pas encore là : il n'y a aucune déconnexion à attendre. Avant (recette S3 du
            // 2026-11-21), la machine restait 30 s en Releasing, ignorait « Amener sur ce PC », puis se croyait
            // à tort sur le PC. Disconnect annule l'essai ; s'ils arrivent quand même, ce sera une connexion non
            // demandée, relâchée comme les autres.
            State = SwitchState.Away;
            _releaseAt = null;
            _retakeAfterRelease = false;
            return commands;
        }
        StartReleasing();
        return commands;
    }

    // « Amener sur ce PC » : demande explicite, donc ni cooldown ni éveil BLE exigé.
    // Les AirPods sont gardés (pas de relâche pour silence) jusqu'au prochain début ou fin de lecture.
    private IReadOnlyList<SwitchCommand> OnTakeRequested()
    {
        _held = true;
        switch (State)
        {
            case SwitchState.Away or SwitchState.Lost:
                return StartSwitching();
            case SwitchState.Releasing:
                _retakeAfterRelease = true; // la déconnexion en cours ne s'annule pas : on les reprendra après
                return None;
            default:
                _releaseAt = null;
                return None;
        }
    }

    // Connexion attendue (Switching) ou non demandée (Windows qui reconnecte de lui-même) :
    // dans les deux cas les AirPods sont là. Si rien ne joue, on les rendra après le délai retenu :
    // 5 s si une pause a eu lieu pendant la connexion, 30 s sinon (sauf s'ils ont été amenés à la main).
    private IReadOnlyList<SwitchCommand> OnConnected()
    {
        bool requested = State == SwitchState.Switching;
        State = SwitchState.OnWindows;
        // Au démarrage du PC (ou au réveil), Windows reconnecte de lui-même les AirPods et les arrache à l'iPhone
        // (journal du 2026-11-26) : personne ne les a demandés, on les rend vite.
        var delay = !requested && InStartupWindow ? options.StartupReleaseDelay : _idleDelay;
        // Règle M : en mode manuel, des AirPods arrivés (à la main, par Windows, au démarrage) restent sur le PC.
        _releaseAt = !_automatic || _playing || _held ? null : Now + delay;
        if (_muted) _unmuteAt = Now + options.UnmuteDelay; // laisser à Windows le temps de passer le son aux AirPods
        return None;
    }

    private IReadOnlyList<SwitchCommand> OnDisconnected()
    {
        switch (State)
        {
            case SwitchState.OnWindows:
                // R5 + R6 : quelqu'un d'autre les a pris. On ne les reprend pas aussitôt,
                // et on coupe le son du PC pour qu'il ne sorte pas des haut-parleurs.
                State = SwitchState.Lost;
                _lostAt = Now;
                _earPausedFrom = null;
                _releaseAt = null;
                _held = false;
                return _playing ? [SwitchCommand.PauseMedia] : None;
            case SwitchState.Releasing:
                State = SwitchState.Away;
                if (_retakeAfterRelease && (AirPodsAwake || _held)) return StartSwitching();
                return None;
            case SwitchState.Switching:
                State = SwitchState.Away;
                return None;
            default:
                return None;
        }
    }

    // Une pause due aux oreilles est en cours (R8) : les AirPods attendent qu'on remette ou range les écouteurs.
    private bool EarPauseHolding => _earPausedFrom is not null;

    // Fin de la garde R8 sans lecture (oreilles devenues inconnues, case décochée, reprise sans lecteur à relancer) :
    // la relâche normale d'après une pause reprend, pour ne pas garder les AirPods sur le PC pour rien.
    private void EndEarHold()
    {
        bool holding = _earPausedFrom is not null;
        _earPausedFrom = null;
        if (holding && State == SwitchState.OnWindows && _automatic && !_playing && !_held)
            _releaseAt = Now + options.PauseDelay;
    }

    // Règles W3 (ADR-0003) : pause au retrait (P), reprise à la remise, rangés dans le boîtier → rendus (R9).
    private IReadOnlyList<SwitchCommand> OnEarsChanged(EarReading? reading)
    {
        int? before = _ears;
        if (reading is null)
        {
            // Plus de nouvelles (service arrêté, canal fermé) : rien ne se décide sur un état inconnu.
            _ears = null;
            EndEarHold();
            return None;
        }
        int now = reading.InEarCount;
        _ears = now;

        // R9 : rangés dans le boîtier alors qu'ils sont sur le PC : on les rend tout de suite, en mettant d'abord en
        // pause (comme R4). Pas en mode manuel (règle M).
        if (reading.BothInCase && State == SwitchState.OnWindows && _automatic)
        {
            _earPausedFrom = null;
            var commands = _playing ? new[] { SwitchCommand.PauseMedia, SwitchCommand.Disconnect } : [SwitchCommand.Disconnect];
            _held = false;
            StartReleasing();
            return commands;
        }
        if (State != SwitchState.OnWindows || before is null || !_pauseOnRemoval) return None;

        // P : un écouteur de moins pendant une lecture → pause, en retenant combien il y en avait.
        if (now < before && _playing && _earPausedFrom is null)
        {
            _earPausedFrom = before;
            _earPausedAt = Now;
            return [SwitchCommand.PauseMedia];
        }
        // Reprise : revenu au nombre d'avant la pause, dans les 2 min.
        if (_earPausedFrom is { } from && now >= from && !_playing)
        {
            EndEarHold(); // filet : si aucun lecteur ne repart (fermé entre-temps), relâche normale 5 s après
            return [SwitchCommand.ResumeMedia];
        }
        // Remis alors que ça joue déjà (relancé entre-temps) : plus rien à garder.
        if (_earPausedFrom is { } previous && now >= previous) EndEarHold();
        return None;
    }

    private IReadOnlyList<SwitchCommand> OnPauseOnRemovalChanged(bool on)
    {
        _pauseOnRemoval = on;
        if (!on) EndEarHold();
        return None;
    }

    private IReadOnlyList<SwitchCommand> OnTick()
    {
        switch (State)
        {
            case SwitchState.Switching when LinkGivenUp:
                return AbandonSwitch(); // pas de liaison à temps : ils ne viendront pas
            case SwitchState.Switching when Now >= _waitUntil:
                State = SwitchState.Away; // connexion trop longue : on abandonne
                return None;
            case SwitchState.Releasing when Now >= _waitUntil && _link == false:
                // Déconnexion non confirmée par la sortie audio, mais la liaison radio est coupée : les AirPods
                // ne sont certainement plus sur le PC.
                State = SwitchState.Away;
                if (_retakeAfterRelease && (AirPodsAwake || _held)) return StartSwitching();
                _retakeAfterRelease = false;
                return None;
            case SwitchState.Releasing when Now >= _waitUntil:
                // Déconnexion non confirmée : on considère les AirPods toujours là et on réessaiera,
                // sauf si une lecture a repris entre-temps.
                State = SwitchState.OnWindows;
                _retakeAfterRelease = false;
                _releaseAt = !_automatic || _playing || _held ? null : Now + options.SilenceDelay; // règle M : pas de nouvel essai
                return None;
            case SwitchState.Away when _linkReleaseAt is { } cut && Now >= cut:
                _linkReleaseAt = null;
                // Toujours ailleurs, liaison toujours là, toujours rien qui joue : on la coupe (règle S).
                return _link == true && _automatic && !_playing && !_held ? [SwitchCommand.Disconnect] : None;
            case SwitchState.OnWindows when _releaseAt is { } at && Now >= at:
                StartReleasing();
                return [SwitchCommand.Disconnect];
            default:
                return None;
        }
    }

    // R7 : si quelque chose joue, on coupe les haut-parleurs le temps que les AirPods arrivent.
    private IReadOnlyList<SwitchCommand> StartSwitching()
    {
        State = SwitchState.Switching;
        _waitUntil = Now + options.SwitchTimeout;
        _linkClock = Now;
        _linkCameUp = false;
        _linkLost = false;
        return MuteIfPlaying() ? [SwitchCommand.Reconnect, SwitchCommand.MuteSpeakers] : [SwitchCommand.Reconnect];
    }

    // Bascule suivie (R7) : on note ce que fait la liaison pendant la bascule.
    private IReadOnlyList<SwitchCommand> OnLink(bool? up)
    {
        bool? previous = _link;
        _link = up;
        // Règle S (2026-12-03) : au démarrage, au réveil ou au rallumage du Bluetooth, Windows reconnecte de lui-même les
        // AirPods. La liaison radio arrive 20 à 25 s avant la sortie audio (EndpointConnected) : attendre celle-ci les
        // laissait ~27 s sur le PC. Personne ne les a demandés et rien ne joue : on coupe la liaison 2 s après.
        if (up != true) _linkReleaseAt = null;
        else if (previous != true && State == SwitchState.Away && _automatic && !_playing && !_held && InStartupWindow)
            _linkReleaseAt = Now + options.StartupReleaseDelay;
        if (State != SwitchState.Switching || up == previous) return None;
        if (up == true) _linkCameUp = true;
        else if (up == false)
        {
            // Établie puis coupée pendant la bascule : échec. Coupée alors qu'elle n'était qu'un reste de la
            // relâche précédente (~3 s mesurées) : on attend la nouvelle liaison, LinkTimeout à partir de là.
            if (_linkCameUp)
            {
                _linkLost = true;
                return AbandonSwitch();
            }
            _linkClock = Now;
        }
        return None;
    }

    // Bascule suivie : les AirPods ne viendront pas. On abandonne tout de suite (demande de Romsy, recette S3 du
    // 2026-11-21) : l'icône repasse au gris et « Amener sur ce PC » redevient possible. Disconnect annule l'essai
    // en cours chez Windows ; s'ils arrivent quand même, ce sera une connexion non demandée, relâchée comme les autres.
    private IReadOnlyList<SwitchCommand> AbandonSwitch()
    {
        State = SwitchState.Away;
        _held = false;
        _retakeAfterRelease = false;
        return [SwitchCommand.Disconnect];
    }

    // Bascule suivie : les AirPods ne viendront pas (pas de liaison à temps, ou liaison perdue en route).
    private bool LinkGivenUp => State == SwitchState.Switching && _link == false
                                && (_linkLost || Now - _linkClock >= options.LinkTimeout);

    // true si on vient de couper les haut-parleurs (et il faut alors envoyer MuteSpeakers).
    private bool MuteIfPlaying()
    {
        if (!options.MuteWhileSwitching || !_playing || _muted || LinkGivenUp) return false;
        _muted = true;
        _mutedAt = Now;
        _unmuteAt = null;
        return true;
    }

    // R7 : le son revient dans tous les cas. Vérifié après chaque événement : on ne peut donc jamais laisser le PC
    // muet par oubli d'un cas. Bascule suivie : tant que la liaison radio est établie, les AirPods arrivent, et
    // seule la fin de la bascule (SwitchTimeout, 30 s) borne la coupure ; sans liaison lisible, MuteTimeout (20 s).
    private bool ShouldUnmute()
    {
        if (!_muted) return false;
        bool done = State is not (SwitchState.Switching or SwitchState.OnWindows) // abandon, relâche ou perte
                 || (_unmuteAt is { } at && Now >= at)                            // arrivés, et Windows a basculé le son
                 || LinkGivenUp                                                   // ils ne viendront pas
                 || (_link is null && Now - _mutedAt >= options.MuteTimeout)      // liaison illisible : limite fixe
                 || Now - _mutedAt >= options.SwitchTimeout;                      // garde-fou absolu, quoi qu'il arrive
        if (done)
        {
            _muted = false;
            _unmuteAt = null;
        }
        return done;
    }

    private void StartReleasing()
    {
        State = SwitchState.Releasing;
        _releaseAt = null;
        _retakeAfterRelease = false;
        _waitUntil = Now + options.SwitchTimeout;
    }

    // Règle M. Décocher : plus aucune décision automatique en attente (relâche programmée, reprise après relâche qui
    // ne vient pas d'un « Amener ») ; une bascule déjà lancée se termine. Recocher : les règles normales
    // s'appliquent tout de suite à l'état du moment (choix de Romsy, 2026-11-28).
    private IReadOnlyList<SwitchCommand> OnAutomaticChanged(bool on)
    {
        if (on == _automatic) return None;
        _automatic = on;
        if (!on)
        {
            _releaseAt = null;
            _retakeAfterRelease = _retakeAfterRelease && _held;
            return None;
        }
        _held = false; // « gardés à la main » ne vaut qu'en manuel : la bascule normale reprend la main
        // Pendant la garde des oreilles (R8), rien à programmer : on attend qu'elles soient remises ou rangées.
        if (State == SwitchState.OnWindows && !_playing && !EarPauseHolding)
        {
            _releaseAt = Now + options.SilenceDelay;
            return None;
        }
        if (State == SwitchState.Releasing && _playing)
        {
            _retakeAfterRelease = true;
            return None;
        }
        return _playing ? TakeIfPossible() : None;
    }

    // ACAW vient de démarrer, ou le PC sort de veille : début de la fenêtre de démarrage.
    private IReadOnlyList<SwitchCommand> OnStarted()
    {
        _startedAt = Now;
        return None;
    }

    /// <summary>Dans les StartupWindow qui suivent le démarrage d'ACAW ou la sortie de veille.</summary>
    public bool InStartupWindow => _startedAt is { } started && Now - started <= options.StartupWindow;

    private IReadOnlyList<SwitchCommand> OnAirPodsSeen()
    {
        _lastSeen = Now;
        return None;
    }
}
