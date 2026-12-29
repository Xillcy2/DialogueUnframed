using System;
using Meitou.Game.Rendering.Frame;
using Meitou.Modding;
using Meitou.Simulation;
using Meitou.Simulation.Dialogue;

namespace DialogueUnframed;

public sealed class Entry : IMod
{
    public void Initialize(ModContext context)
    {
        var settings = new DialogueSettings();
        context.AddSettings(settings);
        try
        {
            var overlay = new DialogueOverlay(context, typeof(WorldCamera).Assembly, settings);
            context.AddSystem("face-each-other", build => new FaceEachOther(build.Find<DialogueSystem>(), settings), SystemAnchor.End);
            context.AddUi(new Moments.Keys());
            settings.Status = "Ready";
            context.Log("Dialogue Unframed 2.3.0 enabled for native conversations and story moments.");
        }
        catch (Exception error)
        {
            context.Harmony.UnpatchAll(context.Id);
            settings.Status = "Native window";
            context.LogError($"Dialogue Unframed compatibility check failed. Using native dialogue. {error}");
        }
    }
}

public sealed class DialogueSettings
{
    public string Status { get; internal set; } = "Checking";

    [Setting("Start with the original window")]
    public bool Native { get; set; }

    [Setting("Turn to face each other when dialogue opens", Hint = "The person you talk to and your character turn to face each other before the conversation starts.")]
    public bool FaceEachOther { get; set; } = true;

    [Setting("Center dialogue near the bottom", Hint = "Turn this off to use a side column.")]
    public bool Center { get; set; } = true;

    [Setting("Place dialogue on the left", Hint = "Use the left side instead of the center or right.")]
    public bool Left { get; set; }

    [Setting("Speech size (%)", Min = 75, Max = 160)]
    public int Speech { get; set; } = 100;

    [Setting("Reply size (%)", Min = 75, Max = 160)]
    public int Replies { get; set; } = 100;

    [Setting("Column width (%)", Min = 22, Max = 65)]
    public int Width { get; set; } = 46;

    [Setting("Translucent text backing")]
    public bool Backing { get; set; }

    [Setting("Soft-edged dialogue backing", Hint = "Add a dark backing that fades out around the speech and replies.")]
    public bool SoftBacking { get; set; } = true;

    [Setting("Prioritize dialogue over game text", Hint = "Keep the conversation above the HUD and hide non-interactive captions that overlap it.")]
    public bool DialoguePriority { get; set; } = true;

    [Setting("Frame the speaker when dialogue opens", Hint = "Move and zoom the camera once to show the speaker from head to feet.")]
    public bool AutoFrame { get; set; } = true;

    [Setting("Story moments", Hint = "Other mods may move the camera to someone for a single line, such as NEMORA's story moments. Escape or moving the camera ends one.")]
    public bool StoryMoments { get; set; } = true;

    [Setting("Enable speaker camera shortcut", Hint = "Press F8 during a conversation to frame the current speaker again.")]
    public bool Camera { get; set; }
}
