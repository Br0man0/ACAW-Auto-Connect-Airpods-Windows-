namespace Acaw.Core.Hosting;

// Les « ports » : ce dont l'hôte a besoin du monde extérieur, décrit sans rien savoir de Windows.
// Acaw.Windows les implémente avec les vraies API ; les tests les implémentent avec des faux.
// Les événements peuvent être levés depuis n'importe quel thread : l'hôte les remet dans sa file.

/// <summary>État du casque vu par Windows.</summary>
public enum HeadsetState
{
    /// <summary>Connecté à ce PC.</summary>
    Connected,

    /// <summary>Appairé mais pas connecté à ce PC (ailleurs ou libre).</summary>
    Disconnected,

    /// <summary>Inaccessible : Bluetooth coupé, ou casque plus appairé.</summary>
    Absent,
}

/// <summary>Le casque : son état, et les ordres de connexion / déconnexion.</summary>
public interface IHeadsetPort
{
    HeadsetState GetState();

    /// <summary>Demande la connexion. Rend la main tout de suite ; le résultat arrive par <see cref="StateChanged"/>.</summary>
    void Connect();

    /// <summary>Demande la déconnexion. Même fonctionnement que <see cref="Connect"/>.</summary>
    void Disconnect();

    event Action<HeadsetState>? StateChanged;
}

/// <summary>Les lecteurs média du PC (contrôles média de Windows).</summary>
public interface IMediaPort
{
    /// <summary>true si au moins un lecteur est en lecture.</summary>
    bool IsPlaying { get; }

    event Action<bool>? PlayingChanged;

    /// <summary>Met en pause tous les lecteurs en lecture (règle R6), et retient lesquels pour <see cref="ResumePaused"/>.</summary>
    void PauseAll();

    /// <summary>
    /// Relance les lecteurs que le dernier <see cref="PauseAll"/> a mis en pause, et seulement eux (W3 : écouteur remis).
    /// Un lecteur fermé depuis, ou relancé à la main, est ignoré.
    /// </summary>
    void ResumePaused();
}

/// <summary>
/// Les oreilles, vues par le service ACAW (canal AAP, W3). <see cref="Current"/> vaut null quand on ne sait pas :
/// service absent ou arrêté, canal AAP fermé, AirPods ailleurs.
/// </summary>
public interface IEarSensor
{
    Acaw.Core.Ears.EarReading? Current { get; }

    /// <summary>Levé à chaque changement de <see cref="Current"/>, depuis n'importe quel thread.</summary>
    event Action? Changed;
}

/// <summary>Le volume crête du son des applications, hors sons système.</summary>
public interface ISoundMeter
{
    /// <summary>Volume crête actuel, de 0 (silence) à 1.</summary>
    float ReadPeak();
}

/// <summary>La sourdine de la sortie son actuelle (les haut-parleurs), règle R7.</summary>
public interface ISpeakers
{
    /// <summary>Coupe la sortie par défaut, sauf si l'utilisateur l'avait déjà coupée lui-même.</summary>
    void Mute();

    /// <summary>
    /// Rétablit la sortie que <see cref="Mute"/> a coupée, et seulement celle-là. Sans effet sinon.
    /// Appelé aussi au démarrage : si ACAW s'est arrêté brutalement pendant une coupure, le son revient.
    /// </summary>
    void Unmute();
}

/// <summary>
/// La liaison radio (ACL) entre le PC et les AirPods : la première étape d'une connexion, avant la sortie
/// audio. Établie en moins de 4 s quand les AirPods arrivent, jamais quand ils ne viendront pas (guide 4, test L).
/// </summary>
public enum LinkState
{
    /// <summary>Illisible (Bluetooth coupé, API indisponible) : ACAW se passe de cette information.</summary>
    Unknown,

    /// <summary>Établie : les AirPods sont sur ce PC, ou en train d'y venir.</summary>
    Up,

    /// <summary>Coupée.</summary>
    Down,
}

/// <summary>La liaison radio avec les AirPods (règle R7, bascule suivie).</summary>
public interface IRadioLink
{
    LinkState GetState();

    event Action<LinkState>? StateChanged;
}

/// <summary>L'écoute BLE des AirPods.</summary>
public interface IAirPodsRadar
{
    /// <summary>Levé à chaque annonce BLE des AirPods configurés.</summary>
    event Action? AirPodsSeen;

    /// <summary>Levé si l'écoute s'arrête d'elle-même (Bluetooth coupé…).</summary>
    event Action? Stopped;

    void Start();

    void Stop();
}

/// <summary>L'interrupteur Bluetooth de Windows (paramètres rapides), vu par l'icône.</summary>
public enum RadioPower
{
    /// <summary>Bluetooth allumé.</summary>
    On,

    /// <summary>Bluetooth coupé dans Windows (ou mode Avion).</summary>
    Off,

    /// <summary>Aucune radio Bluetooth : adaptateur en train de changer de pilote, ou absent.</summary>
    Missing,
}

/// <summary>La radio Bluetooth du PC : son état, et de quoi la rallumer.</summary>
public interface IBluetoothRadio
{
    RadioPower State { get; }

    /// <summary>Levé quand l'état change (ou que la radio apparaît, disparaît), depuis un thread de Windows.</summary>
    event Action? StateChanged;

    /// <summary>Rallume le Bluetooth, comme l'interrupteur des paramètres rapides. false si Windows a refusé.</summary>
    Task<bool> TurnOnAsync();
}
