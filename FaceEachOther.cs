using System;
using System.Numerics;
using System.Threading;
using Meitou.Simulation;
using Meitou.Simulation.Dialogue;
using Meitou.Simulation.Locks;
using Meitou.Simulation.Movement;

namespace DialogueUnframed;

/// <summary>
/// What the turn system did for the open conversation, read by the host. <c>NpcTarget</c> / <c>PlayerTarget</c>: the yaw each was turned to
/// (NaN: not turned). <c>*StartOff</c>: how far its drawn body was from that target when the hold began (radians, for the log).
/// <c>NpcStopped</c>: the NPC was walking and is held still for the turn.
/// </summary>
internal sealed record FacingHold(CharacterId Npc, CharacterId Player, long Began, float NpcTarget, float PlayerTarget,
    float NpcStartOff, float PlayerStartOff, bool NpcStopped);

/// <summary>
/// While a conversation view exists (the world runs only until the dialogue window pauses it), turns the NPC and the talking player character
/// to face each other in the serial Schedule phase (docs/simulation.md "Threading"), and after the movement step (the parallel Move phase) gives
/// them that facing again and holds a walking NPC still. The drawn bodies follow at the game's own rate (AnimationSystem.FollowFacing);
/// DialogueOverlay holds the window until they have. Nobody's path, task or orders are touched, so a walker walks on when the conversation ends.
/// </summary>
internal sealed class FaceEachOther(DialogueSystem dialogue, DialogueSettings settings) : ITickSystem
{
    /// <summary>The longest the window waits for the turn: 0.5 s at 30 ticks a second.</summary>
    public const int HoldTicks = 15;

    private static FacingHold published;

    /// <summary>The latest hold (null: no conversation, or the setting is off). Any thread. Not cleared while the world is paused.</summary>
    public static FacingHold Published => Volatile.Read(ref published);

    private CharacterId heldNpc = CharacterId.None, heldPlayer = CharacterId.None;
    private long began;
    private float npcTarget = float.NaN, playerTarget = float.NaN, npcStart = float.NaN, playerStart = float.NaN;
    private bool npcStopped;
    /// <summary>The slots turned this tick (-1: none), for <see cref="Move"/>.</summary>
    private int npcSlot = -1, playerSlot = -1;

    public void Schedule(World world)
    {
        npcSlot = playerSlot = -1;
        var view = dialogue != null && settings.FaceEachOther ? dialogue.PublishConversation() : null;
        if (view is null)
        {
            if (!heldNpc.IsNone) Clear();
            return;
        }
        if (view.Npc != heldNpc || view.Player != heldPlayer)
        {
            Clear();
            (heldNpc, heldPlayer, began) = (view.Npc, view.Player, world.Tick);
        }

        var table = world.Characters;
        if (table.TryResolveNext(view.Npc, out int n) && table.TryResolveNext(view.Player, out int p) && n != p)
        {
            Vector3 npcAt = table.Next[n].Position, playerAt = table.Next[p].Position;
            if (Free(table, n))
            {
                if (Walking(table, n)) npcStopped = true;
                if (Turn(table, n, playerAt, ref npcTarget, ref npcStart)) npcSlot = n;
            }
            if (Free(table, p) && !Walking(table, p) && Turn(table, p, npcAt, ref playerTarget, ref playerStart)) playerSlot = p;
        }
        Interlocked.Exchange(ref published, new FacingHold(heldNpc, heldPlayer, began, npcTarget, playerTarget, npcStart, playerStart, npcStopped));
    }

    /// <summary>
    /// After the movement step, which runs before this system's Move (every system's Move finishes before any Act, World.RunThinkMoveAct): the
    /// turned characters get their yaw back (MovementSystem.Face writes a walker's, and a coasting one's, along its motion) and a walking NPC
    /// takes back its step, so it stands where it was with no speed while its path, task and orders stay as they were, as the game's own
    /// HeldStill does for a stagger. MovementSystem.Stop would end its order (a guard's lift-and-cage orders, ArrestSystem) and still leave the
    /// speed: in the 2026-11-27 live trace the stopped walker coasted 14 ticks facing its old way (MovementSystem.Drive reads Previous), which held
    /// the drawn body 137 deg from the player when the 15-tick wait ended. Parallel: each partition writes only its own slots.
    /// </summary>
    public void Move(World world, Partition partition)
    {
        var table = world.Characters;
        if (npcSlot >= partition.Start && npcSlot < partition.End)
        {
            ref var h = ref table.Next[npcSlot];
            if (npcStopped)
            {
                h.Position = table.Previous[npcSlot].Position;
                h.Velocity = Vector3.Zero;
                table.Cold(npcSlot)!.AgentSpeed = 0;
            }
            h.Yaw = npcTarget;
        }
        if (playerSlot >= partition.Start && playerSlot < partition.End) table.Next[playerSlot].Yaw = playerTarget;
    }

    private void Clear()
    {
        heldNpc = heldPlayer = CharacterId.None;
        npcTarget = playerTarget = npcStart = playerStart = float.NaN;
        npcStopped = false;
        Interlocked.Exchange(ref published, null);
    }

    /// <summary>
    /// Not carried, held, down, in combat or dormant: the cases where the game does not turn the drawn body at its normal rate. Dormant is read
    /// from <c>Previous</c>: the game marks it there after BeginTick has copied <c>Next</c> (CharacterTable.MarkDormant), as AnimationSystem does.
    /// </summary>
    private static bool Free(CharacterTable table, int slot) =>
        table.Cold(slot) is { CarriedBy.IsNone: true, InSomething: HeldState.None, InCombat: false } cold
        && cold.Medical is not { Incapacitated: true }
        && !table.Previous[slot].Dormant;

    private static bool Walking(CharacterTable table, int slot) => (table.Next[slot].Flags & (ushort)MoveFlags.AnyPath) != 0;

    /// <summary>
    /// Faces the character at <paramref name="slot"/> toward <paramref name="at"/> (nothing on one spot); records the target and the first gap.
    /// False when it was not turned.
    /// </summary>
    private static bool Turn(CharacterTable table, int slot, Vector3 at, ref float target, ref float startOff)
    {
        ref var h = ref table.Next[slot];
        if (FacingMath.SameSpot(h.Position.X, h.Position.Z, at.X, at.Z)) return false;
        float yaw = FacingMath.YawTo(h.Position.X, h.Position.Z, at.X, at.Z);
        if (float.IsNaN(startOff))
        {
            float drawn = table.Cold(slot)?.Animation is { HasDrawYaw: true } a ? a.DrawYaw : h.Yaw;
            startOff = FacingMath.Wrap(drawn - yaw);
        }
        h.Yaw = yaw;
        target = yaw;
        return true;
    }
}
