using System;
using Meitou.Game.Ui;
using Meitou.Simulation;

namespace DialogueUnframed;

/// <summary>
/// Story moments for other mods: the camera glides to someone, their line shows in the unframed style, and the view glides back by itself.
/// No conversation is opened, nothing in the world changes and the game keeps running. Call from the host thread (a mod's frame callback).
/// </summary>
public static class Moments
{
    public const int Version = 1;

    /// <summary>The player has story moments on and the overlay works.</summary>
    public static bool Available => DialogueOverlay.MomentsOn;

    /// <summary>A moment or a conversation is on screen, or the view is still gliding.</summary>
    public static bool Busy => DialogueOverlay.MomentBusy;

    /// <summary>
    /// Shows one line. False, with nothing shown, when another moment or a conversation is on, a window is open, or the speaker is not drawn
    /// or is far from where the player is looking.
    /// </summary>
    public static bool Show(CharacterId speaker, string name, string text, float seconds) =>
        DialogueOverlay.ShowMoment(speaker, name, text, Math.Clamp(seconds, 2, 12));

    /// <summary>Ends the moment and gives the view back.</summary>
    public static void Stop() => DialogueOverlay.StopMoment();

    internal sealed class Keys : IUiExtension
    {
        public string Id => "DialogueUnframed.moments";
        public void Register(UiRegistration registration) => registration.AddKeyInput(key => key.Cancel && DialogueOverlay.StopMoment());
    }
}
