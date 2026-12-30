using System;
using System.Collections.Generic;
using System.Linq;
using System.Globalization;
using System.Numerics;
using System.Reflection;
using HarmonyLib;
using Meitou.Data.Ui;
using Meitou.Data.Textures;
using Meitou.Game.Host;
using Meitou.Game.Host.Input;
using Meitou.Game.Rendering.Ui;
using Meitou.Game.Ui;
using Meitou.Modding;
using Meitou.Simulation;
using Meitou.Simulation.Dialogue;
using Meitou.Simulation.Movement;

namespace DialogueUnframed;

internal sealed class DialogueOverlay
{
    private const string Prefix = "unframed:";
    private const string Choice = "dialogue-choice:";
    private const string Font = "Kenshi_StandardFont_Medium";
    private const int HistoryLimit = 32;
    private static readonly Vector4 Voice = new(1, 0.98f, 0.91f, 1);
    private static readonly Vector4 Focus = new(1, 0.82f, 0.49f, 1);
    private static readonly Vector4 Secondary = new(.93f, .89f, .81f, 1);
    private static DialogueOverlay current;

    private readonly ModContext context;
    private readonly DialogueSettings settings;
    private readonly ConversationCamera camera = new();
    private readonly FieldInfo playerField, widthField, heightField, screensField;
    // Meitou 0.28: the interface's session is the internal property Session of type ClientSession (a local game's WorldSession, or a
    // multiplayer client's replica, where the game's own dialogue window is left alone).
    private readonly PropertyInfo sessionField;
    private readonly PropertyInfo snapshot, standardPixels, stealthView, showNames, follow;
    private readonly MethodInfo project, tagAnchor, nativeAction, nativeChoices, pick, close;
    private readonly Dictionary<(string Text, float Width, int Size, int Height), float> measurements = new();
    private readonly List<string> history = new();
    private readonly List<UiControl> visibleReplies = new();
    private object dialogue, player, session;
    private ConversationView branch;
    private UiRect zone;
    private int selected, first, generation, speechOffset, nextSpeechOffset, replyCount;
    private bool alternate, compact, showHistory, failed, choiceSent, settling;
    private (CharacterId Npc, CharacterId Player) holdKey;
    private long holdSeen = -1, holdBegan = -1;
    private bool holdLogged;
    private string heldName;
    private int heldGeneration;

    public DialogueOverlay(ModContext context, Assembly engine, DialogueSettings settings)
    {
        this.context = context;
        this.settings = settings;
        var window = engine.GetType("Meitou.Game.Ui.DialogueWindow", true);
        var owner = engine.GetType("Meitou.Game.PlayerInterface", true);
        playerField = AccessTools.GetDeclaredFields(window).Single(field => field.FieldType == owner);
        sessionField = Property(owner, "Session");
        snapshot = Property(sessionField.PropertyType, "CurrentSnapshot");
        canMeasure = Property(owner, "CanMeasureUiText");
        textures = Property(owner, "UiTextures");
        nativeHud = Property(owner, "NativeMeitouHud");
        composer = Property(owner, "HudComposer");
        dialogActive = Field(composer.PropertyType, "_frontendDialogActive");
        choices = Method(window, "Choices", typeof(ConversationView));
        skipScreen = Property(typeof(MyGuiScreenHost), "SkipScreen");
        Patch(AccessTools.DeclaredMethod(typeof(MyGuiScreenHost), "Arrange") ?? throw new MissingMethodException("MyGuiScreenHost", "Arrange"), prefix: nameof(BeforeArrange));
        Patch(AccessTools.DeclaredMethod(engine.GetType("Meitou.Game.Ui.Hud.MeitouDialogueWindow", true), "Draw") ?? throw new MissingMethodException("MeitouDialogueWindow", "Draw"),
            prefix: nameof(BeforeNativePanel));
        measureText = Method(owner, "MeasureUiPixelText", typeof(string), typeof(float), typeof(int), typeof(float));
        widthField = Field(owner, "Width");
        heightField = Field(owner, "Height");
        screensField = Field(owner, "FaithfulScreens");
        if (AccessTools.Property(owner, "Picking") is { } found && AccessTools.Method(found.PropertyType, "Blockers") is { } solid
            && AccessTools.Property(solid.ReturnType.GenericTypeArguments[^1].GenericTypeArguments[0], "T") is { } distance
            && AccessTools.Method(found.PropertyType, "FaceHit") is { } wall && AccessTools.Property(found.PropertyType, "ClosedBuildingHit") is { } house)
            (picking, blockers, hitAt, faceHit, closed) = (found, solid, distance, wall, house);
        else context.Log("Story moments cannot check for walls in this game version.");
        standardPixels = Property(owner, "StandardPixels");
        project = Method(owner, "Project", typeof(Vector3));
        stealthView = Property(owner, "StealthView");
        showNames = Property(owner, "ShowNames");
        tagAnchor = AccessTools.DeclaredMethod(stealthView.PropertyType, "TagAnchor")
            ?? throw new MissingMethodException(stealthView.PropertyType.FullName, "TagAnchor");
        drawnHead = AccessTools.Property(stealthView.PropertyType, "DrawnHead");   // null in a game without it: framed as standing
        follow = Property(owner, "Follow");
        nativeAction = Method(window, "DialogueAction", typeof(MyGuiEvent));
        nativeChoices = Method(window, "Choices", typeof(ConversationView));
        var host = screensField.FieldType;
        pick = Method(host, "HitTest", typeof(Vector2));
        close = Method(host, "Close", typeof(string));
        var mouseUp = AccessTools.DeclaredMethod(owner, "MouseUp") ?? throw new MissingMethodException(owner.FullName, "MouseUp");

        Patch(Method(owner, "AddFrameControls", typeof(List<UiControl>), typeof(bool)), postfix: nameof(AfterFrameControls));
        Patch(Method(window, "AddDialogueChoices", typeof(List<UiControl>)), postfix: nameof(AfterChoices));
        Patch(Method(window, "SyncDialogueScreen"), prefix: nameof(BeforeSync), postfix: nameof(AfterSync));
        Patch(Method(typeof(ClientSession), "CameraAt"), prefix: nameof(BeforeCamera));   // on the base session since Meitou 0.28
        Patch(Method(window, "DialogueKey", typeof(Key)), prefix: nameof(BeforeKey), postfix: nameof(AfterKey));
        Patch(nativeAction, prefix: nameof(BeforeAction));
        Patch(Method(host, "PointerDown", typeof(Vector2)), prefix: nameof(BeforePointerDown));
        Patch(Method(host, "Wheel", typeof(Vector2), typeof(float)), prefix: nameof(BeforeWheel));
        Patch(mouseUp, postfix: nameof(AfterMouseUp));
        current = this;
        context.AddDebugCommand("Dialogue Unframed status", _ => settings.Status);
        context.AddDebugCommand("Recent conversation", _ => history.Count == 0 ? "No conversation yet." : string.Join("\n", history));
    }

    private readonly PropertyInfo canMeasure, textures;
    private readonly MethodInfo measureText;

    /// <summary>The interface's own text measure and pictures. They work in the Meitou style too, which has no UiPainter.</summary>
    private sealed record Ruler(MethodInfo Measure, object Player, UiTextureStore Store)
    {
        public UiPainter.TextSize MeasurePixelText(string text, float width, int pixels, float scale) =>
            (UiPainter.TextSize)Measure.Invoke(Player, new object[] { text, width, pixels, scale });
        public bool HasTexture(string name) => Store.HasTexture(name);
        public void SetImage(string name, RgbaImage image, bool srgb) => Store.SetImage(name, image, srgb);
    }

    private static FieldInfo Field(Type type, string name) => AccessTools.Field(type, name)
        ?? throw new MissingFieldException(type.FullName, name);
    private static PropertyInfo Property(Type type, string name) => AccessTools.Property(type, name)
        ?? throw new MissingMemberException(type.FullName, name);
    private static MethodInfo Method(Type type, string name, params Type[] args) => AccessTools.DeclaredMethod(type, name, args)
        ?? throw new MissingMethodException(type.FullName, name);
    private void Patch(MethodInfo target, string prefix = null, string postfix = null) =>
        context.Harmony.Patch(target,
            prefix: prefix == null ? null : new HarmonyMethod(typeof(DialogueOverlay), prefix),
            postfix: postfix == null ? null : new HarmonyMethod(typeof(DialogueOverlay), postfix));

    private static void AfterFrameControls(object __instance, List<UiControl> __0)
    {
        var mod = current;
        if (mod != null && !mod.failed && ReferenceEquals(__instance, mod.player)) mod.DrawMoment(__0);
        if (mod == null || mod.failed || !mod.settings.DialoguePriority || !ReferenceEquals(__instance, mod.player)
            || mod.screensField.GetValue(mod.player) is not MyGuiScreenHost host
            || host.OpenScreens.LastOrDefault() != "dialogue") return;

        var column = __0.Where(IsColumnControl).ToArray();
        if (column.Length == 0) return;
        // Preserve actionable widgets and labels outside the dialogue column.
        var zone = mod.zone;
        __0.RemoveAll(c => IsColumnControl(c) || (c.Caption.Length != 0 && c.Action.Length == 0
            && c.Pickable == false && Overlaps(zone, c.Clip is { } clip ? c.Bounds.Intersect(clip) : c.Bounds)));
        __0.AddRange(column);
    }

    private static bool IsColumnControl(UiControl control) =>
        control.Name.StartsWith(Prefix, StringComparison.Ordinal)
        && !control.Name.StartsWith(Prefix + "name-", StringComparison.Ordinal);

    private static void AfterChoices(object __instance, List<UiControl> __0)
    {
        if (current is not { } mod) return;
        // The Meitou style lays the original window's replies out for nobody: made here, as DialogueChoiceLayout makes them.
        if (mod.nativeHud.GetValue(mod.playerField.GetValue(__instance)) is true && !__0.Any(c => c.Action.StartsWith(Choice, StringComparison.Ordinal))
            && __0.FirstOrDefault(c => c.Name == "PlayerDialog") is { } box
            && ((WorldSnapshot)mod.snapshot.GetValue(mod.sessionField.GetValue(mod.playerField.GetValue(__instance)))).Conversation is { } talk)
        {
            var texts = (IReadOnlyList<string>)mod.choices.Invoke(__instance, new object[] { talk });
            for (int i = 0; i < texts.Count; i++)
                __0.Add(new(Choice + i, "Button", box.Bounds, $"{i + 1}. {texts[i]}", Choice + i, "", true, EmptyProperties, Vector4.Zero));
        }
        mod.Arrange(__instance, __0);
        mod.shown = !mod.failed && __0.Any(IsColumnControl);
        // The Meitou style draws its own dialogue panel: the original's window, which it leaves out, is only there for our column.
        if (!mod.shown && mod.nativeHud.GetValue(mod.player ?? mod.playerField.GetValue(__instance)) is true) __0.Clear();
    }

    /// <summary>The Meitou style leaves the original's dialogue screen out of the arrangement; our column is made from it.</summary>
    private static void BeforeArrange(MyGuiScreenHost __instance)
    {
        if (current is not { failed: false } mod || skipScreen.GetValue(__instance) is not Func<string, bool> skip || ReferenceEquals(skip, ourSkip)) return;
        if (!ReferenceEquals(skip, theirSkip)) (theirSkip, ourSkip) = (skip, id => id != "dialogue" && skip(id));
        skipScreen.SetValue(__instance, ourSkip);
    }

    /// <summary>The Meitou style's own dialogue panel is held back only while our column shows.</summary>
    private static bool BeforeNativePanel(ref bool __result)
    {
        if (current is not { failed: false, shown: true } mod || mod.screensField.GetValue(mod.player) is not MyGuiScreenHost host || !host.IsOpen("dialogue")) return true;
        __result = false;
        // With its panel held back the native HUD must not take the clicks and keys either: they go to our column, as in the original style.
        if (host.OpenScreens.LastOrDefault() == "dialogue" && mod.composer.GetValue(mod.player) is { } hud) mod.dialogActive.SetValue(hud, false);
        return false;
    }

    private static PropertyInfo skipScreen;
    private static Func<string, bool> theirSkip, ourSkip;
    private readonly PropertyInfo nativeHud, composer;
    private readonly FieldInfo dialogActive;
    private readonly MethodInfo choices;
    private bool shown;

    private static bool BeforeSync(object __instance)
    {
        var mod = current;
        if (mod == null || mod.failed) return true;
        var owner = mod.playerField.GetValue(__instance);
        if (mod.sessionField.GetValue(owner) is not WorldSession world
            || world.Simulation.IsPaused
            || world.CurrentSnapshot.Conversation is not { } talk
            || (ReferenceEquals(world, mod.session) && mod.branch != null)) return true;
        var actor = world.CurrentSnapshot.Characters.FirstOrDefault(c => c.Id == talk.Player);
        if (actor == null) return true;
        var library = world.World.Systems.OfType<AnimationSystem>().FirstOrDefault()?.Library;
        bool moving = library != null && actor.Animations.Any(layer => layer.Weight > .05f
            && layer.Definition >= 0 && layer.Definition < library.Definitions.Count
            && library.Definitions[layer.Definition].MoveSpeed != 0);
        if (moving && !mod.settling) mod.context.Log("Waiting for the player's movement animation to settle before dialogue.");
        mod.settling = moving;
        if (moving) return false;
        return !(mod.settings.FaceEachOther && mod.Turning(world, talk));
    }

    /// <summary>
    /// Whether the window should wait for the two to finish turning (FaceEachOther): until every turned character's drawn body is within 10° of
    /// the yaw the system turned it to, at most <see cref="FaceEachOther.HoldTicks"/> ticks counted from the first frame this wait ran for the
    /// conversation (after the movement wait).
    /// </summary>
    private bool Turning(WorldSession world, ConversationView talk)
    {
        var snapshot = world.CurrentSnapshot;
        var hold = FaceEachOther.Published;
        bool mine = hold is not null && hold.Npc == talk.Npc && hold.Player == talk.Player;
        if (holdKey != (talk.Npc, talk.Player) || holdSeen < 0 || (mine && hold.Began != holdBegan && holdBegan >= 0))
        {
            holdKey = (talk.Npc, talk.Player);
            holdSeen = snapshot.Tick;
            holdLogged = false;
        }
        if (!mine && holdBegan >= 0)   // an earlier hold of this pair ended before its window opened: start a fresh count
        {
            holdSeen = snapshot.Tick;
            holdBegan = -1;
            holdLogged = false;
        }
        if (mine) holdBegan = hold.Began;
        long waited = snapshot.Tick - holdSeen;

        float Gap(CharacterId id, float target)
        {
            if (float.IsNaN(target)) return float.NaN;
            var who = snapshot.Characters.FirstOrDefault(x => x.Id == id);
            if (who == null) return float.NaN;
            return MathF.Abs(FacingMath.Wrap((float.IsNaN(who.DrawYaw) ? who.Yaw : who.DrawYaw) - target));
        }
        float npcGap = mine ? Gap(talk.Npc, hold.NpcTarget) : float.NaN, playerGap = mine ? Gap(talk.Player, hold.PlayerTarget) : float.NaN;
        float tolerance = 10 * FacingMath.Degree;
        bool settled = mine && !(npcGap > tolerance) && !(playerGap > tolerance);   // NaN (not turned) counts as settled
        if (!settled && waited < FaceEachOther.HoldTicks) return true;

        if (!holdLogged)
        {
            holdLogged = true;
            string Shown(float gap, float target) => float.IsNaN(target) ? "not turned" : float.IsNaN(gap) ? "not drawn" : $"{gap / FacingMath.Degree:0} deg off";
            string Start(float off) => float.IsNaN(off) ? "-" : $"{MathF.Abs(off) / FacingMath.Degree:0} deg";
            context.Log($"Facing at window open after {waited} ticks{(settled ? "" : " (cap)")}: " +
                $"NPC {Shown(npcGap, mine ? hold.NpcTarget : float.NaN)} (started {Start(mine ? hold.NpcStartOff : float.NaN)}{(mine && hold.NpcStopped ? ", stopped walking" : "")}), " +
                $"player {Shown(playerGap, mine ? hold.PlayerTarget : float.NaN)} (started {Start(mine ? hold.PlayerStartOff : float.NaN)}).");
        }
        holdSeen = -1;
        return false;
    }

    private static void BeforeCamera(ClientSession __instance)
    {
        var mod = current;
        if (mod == null || mod.failed || __instance is not WorldSession world) return;
        try { mod.camera.Advance(world); }
        catch (Exception error) { mod.Fail(error); }
    }

    private static void AfterSync(object __instance, bool __runOriginal)
    {
        var mod = current;
        if (mod == null || mod.failed || !__runOriginal) return;
        try
        {
            mod.settling = false;
            mod.Sync(__instance, frameOpening: true);
        }
        catch (Exception error) { mod.Fail(error); }
    }

    private void Sync(object window, bool frameOpening = false)
    {
        var owner = playerField.GetValue(window);
        var worldSession = sessionField.GetValue(owner);
        if (!ReferenceEquals(worldSession, session))
        {
            history.Clear();
            ChangeBranch(null);
            camera.SetSession(worldSession as WorldSession);
        }
        dialogue = window;
        player = owner;
        session = worldSession;
        var talk = ((WorldSnapshot)snapshot.GetValue(session)).Conversation;
        if (SameBranch(branch, talk) || (!frameOpening && branch == null)) return;

        bool opening = branch == null && talk != null;
        if (talk != null) moment = null;   // a real conversation takes over, and gives back the view from before the moment
        if (talk == null)
        {
            alternate = false;
            camera.Return();
            holdSeen = -1;
            holdBegan = -1;
        }
        ChangeBranch(talk);
        if (frameOpening && opening && settings.AutoFrame) FrameSpeaker();
        if (talk != null && !string.IsNullOrWhiteSpace(talk.Text))
            Remember($"{talk.SpeakerName}: {talk.Text}");
    }

    private void FrameSpeaker()
    {
        if (session is not WorldSession world || branch == null) return;
        // A conversation without a speaker shows the NPC's side (DialogueSystem.RefreshView falls back to the NPC).
        var who = branch.Speaker.IsNone ? branch.Npc : branch.Speaker;
        var actor = world.CurrentSnapshot.Characters.FirstOrDefault(c => c.Id == who);
        if (actor == null) return;

        // Only the NPC the turn system turned has a facing known to point at the player; any other speaker keeps today's framing.
        float? face = null;
        if (settings.FaceEachOther && who == branch.Npc && FaceEachOther.Published is { } hold
            && hold.Npc == branch.Npc && hold.Player == branch.Player && !float.IsNaN(hold.NpcTarget))
            face = hold.NpcTarget;
        Frame(actor, face, null);
    }

    private float HeightOf(CharacterSnapshot actor) =>
        Math.Max(18, ((Vector3)tagAnchor.Invoke(stealthView.GetValue(player), new object[] { actor, actor.Position })).Y - actor.Position.Y);

    /// <summary>For a story moment: as high as they are drawn. Someone crouching at a fire or lying dead is framed closer, or the text would cover them.</summary>
    private float DrawnHeightOf(CharacterSnapshot actor)
    {
        float standing = HeightOf(actor);
        var view = stealthView.GetValue(player);
        return drawnHead?.GetValue(view) is Func<CharacterId, Vector3?> head && head(actor.Id) is { } at
            ? Math.Clamp(at.Y + 4 - actor.Position.Y, 11, standing) : standing;
    }

    private void Frame(CharacterSnapshot actor, float? face, CharacterId? keep, (float, float)? shot = null)
    {
        var feet = actor.Position;
        float height = keep != null ? DrawnHeightOf(actor) : HeightOf(actor);
        var (before, after) = camera.Focus(feet, height, face, (CharacterId?)follow.GetValue(player), value => follow.SetValue(player, value), keep, shot);
        if (!float.IsNaN(before))
            context.Log($"Camera shot: speaker face angle {MathF.Abs(before) / FacingMath.Degree:0} deg -> {MathF.Abs(after) / FacingMath.Degree:0} deg.");
    }

    private readonly PropertyInfo picking, closed, hitAt, drawnHead;
    private readonly MethodInfo blockers, faceHit;
    private const float MomentReach = 1200, MomentFade = .35f;
    private sealed record Moment(CharacterId Who, string Name, string Text, float Seconds, long Began, Moment[] Rest);
    private Moment moment;

    internal static bool MomentsOn => current is { failed: false } mod && mod.settings.StoryMoments && mod.settings.AutoFrame;
    internal static bool MomentBusy => current is { } mod && (mod.moment != null || mod.branch != null || mod.camera.Busy);

    internal static bool ShowMoment(CharacterId who, string name, string text, float seconds) => ShowScene([who], [name], [text], [seconds]);

    internal static bool ShowScene(CharacterId[] who, string[] names, string[] texts, float[] seconds)
    {
        if (!MomentsOn || MomentBusy || texts.Any(string.IsNullOrWhiteSpace)) return false;
        var all = who.Select((w, i) => new Moment(w, names[i] ?? "", texts[i], Math.Clamp(seconds[i], 2, 12), 0, [])).ToArray();
        return Begin(all[0] with { Rest = all[1..] }, false);
    }

    /// <summary>Goes to one speaker. The view from before the first one is kept until the last is done.</summary>
    private static bool Begin(Moment next, bool cut)
    {
        var mod = current;
        try
        {
            var (who, name, text, _, _, _) = next;
            if (mod.player == null || mod.session is not WorldSession world || mod.screensField.GetValue(mod.player) is not MyGuiScreenHost host
                || host.OpenScreens.Any() || world.CurrentSnapshot.Characters.FirstOrDefault(c => c.Id == who) is not { } actor) return false;
            var at = world.Camera.Save();
            if (!at.WasFree && Vector2.Distance(at.PivotXz, new Vector2(actor.Position.X, actor.Position.Z)) > MomentReach) return false;
            // The same person goes on speaking: the view stays.
            if (cut && mod.moment?.Who == who)
            {
                mod.moment = next with { Began = Environment.TickCount64 };
                mod.Remember($"{name}: {text}");
                return true;
            }
            mod.camera.SetSession(world);
            float face = float.IsNaN(actor.DrawYaw) ? actor.Yaw : actor.DrawYaw;
            if (ConversationCamera.ClearShot(world.Camera, actor.Position, mod.DrawnHeightOf(actor), face, mod.Unblocked) is not { } shot) return false;
            mod.Frame(actor, face, who, shot);
            mod.moment = next with { Began = Environment.TickCount64 };
            mod.Remember($"{name}: {text}");
            return true;
        }
        catch (Exception error) { mod.Fail(error); return false; }
    }

    /// <summary>Nothing solid between the two points, by the test the game's own mouse pick uses (walls it cuts away do not count).</summary>
    private bool Unblocked(Vector3 eye, Vector3 chest)
    {
        if (picking == null) return true;   // a game version without it: the shot a conversation would get
        var pick = picking.GetValue(player);
        var line = chest - eye;
        float length = line.Length();
        line /= length;
        // Someone in a house that is not opened up in the view is under its roof.
        if (closed.GetValue(pick) is Func<Vector3, Vector3, float, bool, bool, float?> inside && inside(eye, line, length, true, false) != null) return false;
        // Both ways: a camera inside a wall sees only the back of it.
        var met = (System.Runtime.CompilerServices.ITuple)blockers.Invoke(pick, new object[] { eye, line });
        if ((float)met[0] < length) return false;
        // Every hit counts, also of the shack the speaker stands in (the game's own pick looks past that one).
        foreach (var hit in (System.Collections.IEnumerable)met[1]) if ((float)hitAt.GetValue(hit) < length) return false;
        return faceHit.Invoke(pick, new object[] { eye, line, length }) == null
            && faceHit.Invoke(pick, new object[] { chest, -line, length }) == null;
    }

    internal static bool StopMoment()
    {
        if (current is not { moment: not null } mod) return false;
        mod.moment = null;
        mod.camera.Return();
        return true;
    }

    private void DrawMoment(List<UiControl> controls)
    {
        if (moment is not { } now) return;
        try
        {
            float age = (Environment.TickCount64 - now.Began) / 1000f;
            if (session is not WorldSession world || camera.Released(world, (CharacterId?)follow.GetValue(player))) { moment = null; return; }
            if (age > now.Seconds)
                for (var rest = now.Rest; rest.Length > 0; rest = rest[1..])
                    if (Begin(rest[0] with { Rest = rest[1..] }, true)) return;
            if (age > now.Seconds || screensField.GetValue(player) is not MyGuiScreenHost host || host.OpenScreens.Any()
                || !world.CurrentSnapshot.Characters.Any(c => c.Id == now.Who)) { StopMoment(); return; }
            if (canMeasure.GetValue(player) is not true || textures.GetValue(player) is not UiTextureStore store) return;
            var painter = new Ruler(measureText, player, store);
            int width = (int)widthField.GetValue(player), height = (int)heightField.GetValue(player);
            float line = (float)standardPixels.GetValue(player);
            int speech = (int)(Math.Clamp(Math.Max(line, height * .025f), 20, 50) * settings.Speech / 100), small = (int)(speech * .78f);
            float column = Math.Min(width * .9f, 26 * speech), left = (width - column) / 2, y = 0;
            var next = new List<UiControl>();
            AddText(next, "speaker", now.Name, left, ref y, column, small, height, painter, Focus);
            AddText(next, "speech", now.Text, left, ref y, column, speech, height, painter, Voice);
            // Above the HUD bar. The line fades in while the camera is on its way, and out before it leaves.
            float top = height * .73f - y, shown = Math.Clamp(Math.Min((age - .25f) / MomentFade, (now.Seconds - age) / MomentFade), 0, 1);
            for (int i = 0; i < next.Count; i++)
                next[i] = next[i] with { Bounds = next[i].Bounds with { Y = next[i].Bounds.Y + top }, TextColour = (next[i].TextColour ?? Voice) with { W = shown },
                    Properties = new Dictionary<string, string>(next[i].Properties) { ["TextAlign"] = "Center" } };
            // Taller than the text, so the fade has room above and below a single line.
            zone = new(left, top - speech, column, y + 2 * speech);
            if (settings.SoftBacking && shown > .5f) AddSoftBacking(next, painter, 96, width);
            controls.AddRange(next);
        }
        catch (Exception error) { Fail(error); }
    }

    private static bool SameBranch(ConversationView a, ConversationView b) =>
        ReferenceEquals(a, b) || (a != null && b != null && a.Npc == b.Npc && a.Player == b.Player
            && a.Speaker == b.Speaker && a.Text == b.Text && a.Choices.SequenceEqual(b.Choices) && a.Log.SequenceEqual(b.Log));

    private void ChangeBranch(ConversationView talk)
    {
        branch = talk;
        generation++;
        heldName = null;
        selected = first = speechOffset = nextSpeechOffset = replyCount = 0;
        compact = false;
        choiceSent = false;
        showHistory = false;
        visibleReplies.Clear();
    }

    private void Remember(string line)
    {
        history.Add(line);
        if (history.Count > HistoryLimit) history.RemoveAt(0);
    }

    private void Arrange(object window, List<UiControl> controls)
    {
        if (failed) return;
        try
        {
            Sync(window);
            compact = false;
            visibleReplies.Clear();
            if (branch == null || settings.Native != alternate) return;
            if (canMeasure.GetValue(player) is not true || textures.GetValue(player) is not UiTextureStore store) return;
            var painter = new Ruler(measureText, player, store);
            var talk = ((WorldSnapshot)snapshot.GetValue(session)).Conversation;
            if (!controls.Any(c => c.Name == "PlayerDialog") || controls.Any(c => c.Pickable != false
                && !string.IsNullOrEmpty(c.Action)
                && !c.Action.StartsWith(Choice, StringComparison.Ordinal)
                && c.Action != "mygui:close"
                && !c.Action.StartsWith("mygui:bar:", StringComparison.Ordinal)))
            {
                Fallback("Native window for custom controls: " +
                    string.Join(", ", controls.Where(c => c.Action.Length > 0 && !c.Action.StartsWith(Choice, StringComparison.Ordinal)).Select(c => c.Action).Distinct()));
                return;
            }

            // The host also exposes replies added by UI extensions. Validate against the same list
            // that produced the controls so an extra row retains its native index and callback.
            var replies = controls.Where(c => c.Action.StartsWith(Choice, StringComparison.Ordinal)).ToArray();
            var choices = Choices(talk);
            if (replies.Length != choices.Count || replies.Where((c, i) => c.Action != Choice + i).Any())
            {
                Fallback($"Native window for unmatched replies ({replies.Length} controls for {choices.Count} choices)");
                return;
            }
            replyCount = replies.Length;

            int width = (int)widthField.GetValue(player), height = (int)heightField.GetValue(player);
            float line = (float)standardPixels.GetValue(player);
            int speech = (int)(Math.Clamp(Math.Max(line, height * .022f), 18, 44) * settings.Speech / 100);
            int reply = (int)(Math.Clamp(Math.Max(line, height * .019f), 16, 38) * settings.Replies / 100);
            float feather = Math.Clamp(reply * 3.5f, 45, 96);
            float margin = Math.Max(14, settings.SoftBacking ? feather * 1.25f : reply * 1.4f);
            float column = Math.Min(width - 2 * margin, Math.Clamp(width * settings.Width / 100f, 22 * reply, 34 * reply));
            bool centered = settings.Center && !settings.Left;
            float left = centered ? (width - column) / 2 : settings.Left ? margin : width - margin - column;
            float top = Math.Max(margin, height * (centered ? .43f : .065f));
            float bottom = height - Math.Max(margin, height * .12f);
            if (column <= 0 || bottom - top < 5 * reply) return;

            var next = new List<UiControl>();
            var heading = string.IsNullOrWhiteSpace(talk.SpeakerName) ? "Conversation" : talk.SpeakerName;
            float y = top;
            AddText(next, "speaker", heading, left, ref y, column, reply, height, painter, Secondary);

            string lineText = talk.Text ?? "";
            float footerHeight = reply * 1.8f;
            bool paid = HasPrice(lineText) || replies.Any(c => HasPrice(c.Caption));
            float speechLimit = Math.Max(speech * 1.5f, (bottom - y - footerHeight * (paid ? 4 : 3)) * .55f);
            string page = SpeechPage(painter, lineText, column, speech, height, speechLimit);
            AddText(next, "speech", page, left, ref y, column, speech, height, painter, Voice);
            y += reply * .42f;
            if (speechOffset > 0 || nextSpeechOffset < lineText.Length)
            {
                AddButton(next, "restart-speech", "Start of speech", left, y, column / 2, footerHeight, reply, speechOffset > 0);
                AddButton(next, "next-speech", "More speech", left + column / 2, y, column / 2, footerHeight, reply, nextSpeechOffset < lineText.Length);
                y += footerHeight;
            }
            // The host exposes balance for every conversation. Price markers come from native dialogue effects.
            if (paid)
                AddText(next, "balance", $"Cats: {talk.PlayerMoney:N0}", left, ref y, column, reply, height, painter, Secondary);

            float limit = bottom - footerHeight * 2 - reply * .30f;
            if (y > limit) { Fallback("Native window for long speech"); return; }
            if (showHistory)
            {
                for (int i = history.Count - 1; i >= 0; i--)
                {
                    float h = Measure(painter, history[i], column, reply, height) + reply * .35f;
                    if (y + h > limit) break;
                    AddText(next, "history-" + i, history[i], left, ref y, column, reply, height, painter, Voice);
                }
            }
            else
            {
                for (int i = first; i < replies.Length; i++)
                {
                    var source = replies[i];
                    float inset = Math.Max(9, reply * .75f);
                    float replyWidth = column - inset;
                    float row = Math.Max(reply * 1.55f, Measure(painter, source.Caption, replyWidth, reply, height) + reply * .45f);
                    if (y + row > limit) break;
                    var control = source with
                    {
                        Name = $"{Prefix}{generation}-{i}", Bounds = new(left + inset, y, replyWidth, row),
                        Skin = "", Properties = MergeStyle(source, reply), Background = Backing,
                        TextColour = Voice, HoverColour = Vector4.One, Clip = null
                    };
                    if (i == selected)
                        next.Add(new(Prefix + "selection", "Widget", new(left, y + (row - reply) / 2, 3, reply),
                            "", "", "", true, EmptyProperties, Focus, Pickable: false));
                    next.Add(control);
                    visibleReplies.Add(control);
                    y += row;
                }
                if (replies.Length > 0 && visibleReplies.Count == 0)
                {
                    Fallback("Native window for an oversized reply");
                    return;
                }
                if (first > 0 || visibleReplies.Count < replies.Length)
                {
                    AddButton(next, "previous", "↑ Replies", left, y, column / 2, footerHeight, reply, first > 0);
                    AddButton(next, "next", "↓ Replies", left + column / 2, y, column / 2, footerHeight, reply, first + visibleReplies.Count < replies.Length);
                    y += footerHeight;
                }
            }

            y += reply * .30f;
            AddButton(next, "leave", "Leave", left, y, column / 3, footerHeight, reply);
            AddButton(next, "history", showHistory ? "Replies" : "History", left + column / 3, y, column / 3, footerHeight, reply);
            AddButton(next, "native", "Original", left + 2 * column / 3, y, column / 3, footerHeight, reply);
            if (centered)
            {
                float offset = bottom - y - footerHeight;
                for (int i = 0; i < next.Count; i++)
                {
                    var bounds = next[i].Bounds;
                    next[i] = next[i] with { Bounds = bounds with { Y = bounds.Y + offset } };
                }
                top += offset;
                y += offset;
            }
            zone = new(left, top, column, y + footerHeight - top);
            if (settings.SoftBacking) AddSoftBacking(next, painter, feather, width);
            AddNames(next, (WorldSnapshot)snapshot.GetValue(session), talk, painter, width, height, line);
            controls.Clear();
            controls.AddRange(next);
            settings.Status = "Ready";
            compact = true;
        }
        catch (Exception error) { Fail(error); }
    }

    private void Fallback(string reason)
    {
        if (settings.Status == reason) return;
        settings.Status = reason;
        context.Log(reason);
    }

    private void Fail(Exception error)
    {
        if (failed) return;
        failed = true;
        compact = false;
        heldName = null;
        settings.Status = "Native window after layout failure";
        context.LogError($"Dialogue Unframed restored native dialogue: {error}");
    }

    private Vector4 Backing => settings.Backing && !settings.SoftBacking ? new(0, 0, 0, .60f) : Vector4.Zero;

    private const string FadeTexture = Prefix + "fade";
    private static readonly Dictionary<string, string> EmptyProperties = new();
    private static readonly Dictionary<string, string> FadeProperties = new() { ["ImageTexture"] = FadeTexture };

    private void AddSoftBacking(List<UiControl> controls, Ruler painter, float feather, int width)
    {
        if (!painter.HasTexture(FadeTexture))
            painter.SetImage(FadeTexture, CreateFade(), false);

        // The full-strength center covers the text. The larger translucent edges dissolve into the scene.
        float fadeX = Math.Min(feather * 1.6f, width * .09f);
        float fadeY = Math.Min(feather, zone.Height * .42f);
        var bounds = new UiRect(zone.X - fadeX, zone.Y - fadeY, zone.Width + 2 * fadeX, zone.Height + 2 * fadeY);
        controls.Insert(0, new(Prefix + "shade", "ImageBox", bounds, "", "", "", true, FadeProperties,
            Vector4.Zero, Pickable: false));
    }

    private static RgbaImage CreateFade()
    {
        const int size = 128;
        var rgba = new byte[size * size * 4];
        for (int y = 0; y < size; y++)
        {
            float vertical = FadeAt(y / (size - 1f), .23f);
            for (int x = 0; x < size; x++)
            {
                float horizontal = FadeAt(x / (size - 1f), .13f);
                rgba[(y * size + x) * 4 + 3] = (byte)MathF.Round(225 * horizontal * vertical);
            }
        }
        return new RgbaImage(size, size, rgba);
    }

    private static float FadeAt(float fraction, float edge)
    {
        float distance = Math.Min(fraction, 1 - fraction);
        float t = Math.Min(1, distance / edge);
        return t * t * (3 - 2 * t);
    }

    private static Dictionary<string, string> Style(int pixels, string align = "Left VCenter") => new()
    {
        ["FontName"] = Font, ["FontPixels"] = pixels.ToString(), ["WordWrap"] = "true",
        ["TextAlign"] = align, ["TextShadow"] = "true"
    };

    private static Dictionary<string, string> MergeStyle(UiControl source, int pixels)
    {
        var style = new Dictionary<string, string>(source.Properties);
        foreach (var (key, value) in Style(pixels)) style[key] = value;
        style.Remove("DefaultAction");
        return style;
    }

    private static bool HasPrice(string text)
    {
        if (string.IsNullOrEmpty(text)) return false;
        int start = text.LastIndexOf(" [c.", StringComparison.Ordinal);
        return start >= 0 && text.EndsWith(']')
            && long.TryParse(text.AsSpan(start + 4, text.Length - start - 5), NumberStyles.Number,
                CultureInfo.InvariantCulture, out _);
    }

    private string SpeechPage(Ruler painter, string line, float width, int size, int height, float budget)
    {
        string remaining = line[speechOffset..];
        nextSpeechOffset = line.Length;
        if (Measure(painter, remaining, width, size, height) <= budget) return remaining;

        int[] elements = StringInfo.ParseCombiningCharacters(remaining);
        int low = 1, high = elements.Length - 1;
        while (low < high)
        {
            int mid = (low + high + 1) / 2;
            if (Measure(painter, remaining[..elements[mid]], width, size, height) <= budget)
                low = mid;
            else
                high = mid - 1;
        }
        if (elements.Length < 2) return remaining;
        int split = elements[low];
        int space = remaining.LastIndexOfAny(new[] { ' ', '\n', '\t' }, split - 1, split);
        if (space > split * .75f && remaining.AsSpan(0, space).IndexOf('<') < 0) split = space;
        // Markup belongs to the native painter. Never separate an opening tag from its text.
        if (remaining.IndexOf('<') >= 0 || remaining.IndexOf('#') >= 0) return remaining;
        nextSpeechOffset = speechOffset + split;
        return remaining[..split];
    }

    private float Measure(Ruler painter, string text, float width, int size, int height)
    {
        var key = (text, width, size, height);
        if (measurements.TryGetValue(key, out float result)) return result;
        result = painter.MeasurePixelText(text, width, size, height / 1080f).Height;
        if (measurements.Count >= 512) measurements.Clear();
        measurements.Add(key, result);
        return result;
    }

    private void AddText(List<UiControl> next, string name, string text, float left, ref float y,
        float width, int size, int height, Ruler painter, Vector4 colour)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        float row = Measure(painter, text, width, size, height) + size * .35f;
        next.Add(new(Prefix + name, "TextBox", new(left, y, width, row), text, "", "", true, Style(size), Backing, colour, Pickable: false));
        y += row;
    }

    private void AddButton(List<UiControl> next, string name, string text, float left, float top,
        float width, float height, int size, bool enabled = true) =>
        next.Add(new(Prefix + name, "Button", new(left, top, width, height), text, Prefix + name, "", enabled,
            Style(size, "Center"), Backing, Secondary, Focus));

    private void AddNames(List<UiControl> next, WorldSnapshot view, ConversationView talk, Ruler painter, int width, int height, float line)
    {
        var taken = new List<UiRect> { zone };
        var captioner = stealthView.GetValue(player);
        bool nativeNames = (bool)showNames.GetValue(player);
        int pixels = (int)Math.Clamp(Math.Max(line, height * .014f), 14, 30);
        var actors = view.Characters.Where(a => a.Id == talk.Player || a.Id == talk.Speaker || a.Id == talk.Npc)
            .OrderByDescending(a => a.Id == talk.Speaker);
        foreach (var actor in actors)
        {
            if ((actor.IsPlayer && nativeNames) || string.IsNullOrWhiteSpace(actor.Name)) continue;
            var head = (Vector3)tagAnchor.Invoke(captioner, new object[] { actor, actor.Position });
            if (project.Invoke(player, new object[] { head }) is not Vector2 p) continue;
            if (p.X < 0 || p.X > width || p.Y < 0 || p.Y > height) continue;
            float w = painter.MeasurePixelText(actor.Name, 0, pixels, height / 1080f).Width + pixels;
            for (int offset = 0; offset < 3; offset++)
            {
                var box = new UiRect(Math.Clamp(p.X - w / 2, 0, Math.Max(0, width - w)), p.Y - pixels * (1.4f + offset * 1.5f), w, pixels * 1.4f);
                if (box.Y < 0 || box.Y + box.Height > height || w > width || taken.Any(r => Overlaps(r, box))) continue;
                taken.Add(box);
                next.Add(new(Prefix + "name-" + actor.Id, "TextBox", box, actor.Name, "", "", true,
                    Style(pixels, "Center"), Backing, actor.Id == talk.Speaker ? Focus : Voice, Pickable: false));
                break;
            }
        }
    }

    private static bool Overlaps(UiRect a, UiRect b)
    {
        var shared = a.Intersect(b);
        return shared.Width > 0 && shared.Height > 0;
    }

    private static bool BeforePointerDown(object __instance, Vector2 __0, ref bool __result)
    {
        var mod = current;
        if (mod == null || !mod.compact || !ReferenceEquals(__instance, mod.screensField.GetValue(mod.player))) return true;
        mod.heldName = null;
        if (mod.Hit(__instance, __0) is not { } hit || !hit.Action.StartsWith(Choice, StringComparison.Ordinal)) return true;
        if (hit.Enabled)
        {
            mod.heldName = hit.Name;
            mod.heldGeneration = mod.generation;
        }
        __result = true;
        return false;
    }

    private UiControl Hit(object host, Vector2 position) =>
        pick.Invoke(host, new object[] { position }) is ValueTuple<string, UiControl> hit && hit.Item1 == "dialogue" ? hit.Item2 : null;

    private static void AfterMouseUp(object __instance, object __0, Vector2 __1)
    {
        var mod = current;
        if (mod == null || !ReferenceEquals(__instance, mod.player) || __0.ToString() != "Left") return;
        var name = mod.heldName;
        int version = mod.heldGeneration;
        if (name == null) return;
        mod.heldName = null;
        mod.Sync(mod.dialogue);
        if (mod.compact && mod.generation == version && mod.Hit(mod.screensField.GetValue(mod.player), __1) is { Enabled: true } hit
            && hit.Name == name && mod.visibleReplies.Any(c => c.Name == hit.Name && c.Action == hit.Action))
            mod.nativeAction.Invoke(mod.dialogue, new object[] { new MyGuiEvent("dialogue", hit.Name, hit.Action) });
    }

    private static bool BeforeWheel(object __instance, Vector2 __0, float __1, ref bool __result)
    {
        var mod = current;
        if (mod == null || !mod.compact || mod.showHistory || __1 == 0
            || !ReferenceEquals(__instance, mod.screensField.GetValue(mod.player))
            || !mod.zone.Contains(__0.X, __0.Y)) return true;
        mod.Scroll(__1 > 0 ? -1 : 1);
        __result = true;
        return false;
    }

    private void Scroll(int delta)
    {
        if (replyCount == 0 || (delta > 0 && first + visibleReplies.Count >= replyCount)) return;
        first = Math.Clamp(first + delta, 0, replyCount - 1);
        heldName = null;
    }

    private static bool BeforeAction(object __instance, MyGuiEvent __0)
    {
        var mod = current;
        if (mod == null || !ReferenceEquals(mod.dialogue, __instance)) return true;
        mod.Sync(__instance);
        if (__0.Action.StartsWith(Prefix, StringComparison.Ordinal))
        {
            if (!mod.compact) return false;
            switch (__0.Action[Prefix.Length..])
            {
                case "leave":
                    mod.close.Invoke(mod.screensField.GetValue(mod.player), new object[] { "dialogue" });
                    break;
                case "history":
                    mod.showHistory = !mod.showHistory;
                    break;
                case "native":
                    mod.alternate = !mod.alternate;
                    break;
                case "restart-speech":
                    mod.speechOffset = 0;
                    break;
                case "next-speech":
                    mod.speechOffset = mod.nextSpeechOffset;
                    break;
                case "previous":
                    mod.Scroll(-1);
                    break;
                case "next":
                    mod.Scroll(1);
                    break;
            }
            mod.heldName = null;
            return false;
        }

        if (!__0.Widget.StartsWith(Prefix, StringComparison.Ordinal))
        {
            if (mod.branch != null && TryIndex(__0.Action, out int nativeIndex) && !mod.compact)
                mod.RecordChoice(nativeIndex);
            return true;
        }
        if (!mod.compact || mod.choiceSent || !mod.visibleReplies.Any(c => c.Enabled && c.Action == __0.Action && c.Name == __0.Widget))
            return false;
        if (TryIndex(__0.Action, out int index)) mod.RecordChoice(index);
        return true;
    }

    private static bool TryIndex(string action, out int index)
    {
        index = -1;
        return action.StartsWith(Choice, StringComparison.Ordinal) && int.TryParse(action[Choice.Length..], out index);
    }

    private IReadOnlyList<string> Choices(ConversationView talk) =>
        (IReadOnlyList<string>)nativeChoices.Invoke(dialogue, new object[] { talk });

    private void RecordChoice(int index)
    {
        if (choiceSent || index < 0) return;
        var choices = Choices(branch);
        if (index >= choices.Count) return;
        // UI extension callbacks can leave this conversation open for another action.
        choiceSent = index < branch.Choices.Count;
        heldName = null;
        Remember($"{branch.PlayerName}: {choices[index]}");
    }

    private static bool BeforeKey(object __instance, Key __0, ref bool __result)
    {
        var mod = current;
        if (mod == null || mod.failed) return true;
        mod.Sync(__instance);
        if (mod.branch == null) return true;

        if (__0 == Key.F7)
        {
            mod.alternate = !mod.alternate;
            mod.heldName = null;
        }
        else if (__0 == Key.F8 && mod.settings.Camera)
        {
            mod.FrameSpeaker();
        }
        else if (mod.compact && !mod.showHistory && (__0 == Key.Up || __0 == Key.Down))
        {
            int count = mod.replyCount;
            if (count > 0)
            {
                mod.selected = Math.Clamp(mod.selected + (__0 == Key.Up ? -1 : 1), 0, count - 1);
                if (!mod.visibleReplies.Any(c => c.Action == Choice + mod.selected)) mod.first = mod.selected;
                mod.heldName = null;
            }
        }
        else if (mod.compact && !mod.showHistory && __0 == Key.Enter)
        {
            var reply = mod.visibleReplies.FirstOrDefault(c => c.Action == Choice + mod.selected && c.Enabled);
            if (reply != null) mod.nativeAction.Invoke(__instance, new object[] { new MyGuiEvent("dialogue", reply.Name, reply.Action) });
        }
        else
        {
            if (mod.compact && __0 >= Key.D1 && __0 <= Key.D9
                && (mod.showHistory || mod.choiceSent || !mod.visibleReplies.Any(c => c.Enabled && c.Action == Choice + (__0 - Key.D1))))
            {
                __result = true;
                return false;
            }
            return true;
        }
        __result = true;
        return false;
    }

    private static void AfterKey(Key __0, bool __result)
    {
        var mod = current;
        if (mod == null || mod.branch == null || !__result || __0 < Key.D1 || __0 > Key.D9
            || (mod.compact && (mod.showHistory || !mod.visibleReplies.Any(c => c.Enabled && c.Action == Choice + (__0 - Key.D1))))) return;
        mod.RecordChoice(__0 - Key.D1);
    }
}
