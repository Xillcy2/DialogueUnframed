using System;
using System.Numerics;
using Meitou.Game.Host;
using Meitou.Game.Host.Cameras;
using Meitou.Simulation;

namespace DialogueUnframed;

internal sealed class ConversationCamera
{
    private WorldSession session;
    private CameraRig.Saved? original;
    private CharacterId? originalFollow;
    private Action<CharacterId?> setFollow;
    private Move move;

    private sealed class Move(CameraRig.Saved from, CameraRig.Saved to, bool returning)
    {
        public readonly CameraRig.Saved From = from, To = to;
        public readonly bool Returning = returning;
        public readonly double Duration = Math.Clamp(.68 + .12 * Math.Abs(Math.Log(to.Distance / from.Distance)), .68, 1.15);
        public double Elapsed;
        public long LastFrame = Environment.TickCount64;
        public CameraRig.Saved? LastPose;
    }

    public void SetSession(WorldSession world)
    {
        if (ReferenceEquals(session, world)) return;
        Reset();
        session = world;
    }

    /// <summary>
    /// Glides to a shot of the character standing at <paramref name="feet"/>. With <paramref name="speakerYaw"/> (the speaker's facing) and a
    /// strategy camera, the shot's yaw is turned only as far as it takes to see the face (<see cref="FacingMath.ShotYaw"/>, 60°).
    /// Returns the camera's angle to the face before and after, in radians (NaN without a speaker facing).
    /// </summary>
    public (float Before, float After) Focus(Vector3 feet, float height, float? speakerYaw, CharacterId? follow, Action<CharacterId?> writeFollow)
    {
        var rig = session.Camera;
        var current = rig.Save();
        if (original == null)
        {
            original = current;
            originalFollow = follow;
            setFollow = writeFollow;
        }
        writeFollow(null);
        const float radians = MathF.PI / 180;
        float yaw = rig.Current.Yaw;
        (float Before, float After) angle = (float.NaN, float.NaN);
        if (speakerYaw is { } face && !current.WasFree)
        {
            float shot = FacingMath.ShotYaw(yaw, face, 60 * radians);
            angle = (FacingMath.Wrap(yaw - face), FacingMath.Wrap(shot - face));
            yaw = shot;
        }
        var target = new CameraRig.Saved(new Vector2(feet.X, feet.Z), feet.Y, yaw,
            Math.Clamp(rig.Current.Pitch, 18 * radians, 27 * radians), height * 2.5f, false, default);
        move = new Move(current, target, false);
        return angle;
    }

    public void Return()
    {
        if (original is { } saved)
            move = new Move(session.Camera.Save(), saved, true);
    }

    public void Advance(WorldSession world)
    {
        if (!ReferenceEquals(session, world) || move is not { } active) return;
        var rig = world.Camera;
        if (active.LastPose is { } last && UserMoved(last, rig.Save()))
        {
            if (active.Returning) Reset();
            else move = null;
            return;
        }

        long now = Environment.TickCount64;
        // Use rendered time. A slow frame must not skip the intervening motion.
        active.Elapsed += Math.Clamp((now - active.LastFrame) / 1000.0, 0, .05);
        active.LastFrame = now;
        float t = (float)Math.Min(active.Elapsed / active.Duration, 1);
        if (t >= 1)
        {
            rig.Restore(active.To);
            move = null;
            if (active.Returning)
            {
                setFollow(originalFollow);
                Reset();
            }
            return;
        }

        float eased = t * t * (3 - 2 * t);
        Apply(rig, active.From, active.To, eased);
        active.LastPose = rig.Save();
    }

    private static bool UserMoved(CameraRig.Saved last, CameraRig.Saved now)
    {
        if (last.WasFree != now.WasFree) return true;
        if (last.WasFree)
            return Vector3.DistanceSquared(last.Free.Eye, now.Free.Eye) > .04f
                || Vector3.DistanceSquared(last.Free.Forward, now.Free.Forward) > .000001f;
        return Vector2.DistanceSquared(last.PivotXz, now.PivotXz) > .04f
            || Math.Abs(MathF.IEEERemainder(last.Yaw - now.Yaw, MathF.Tau)) > .001f
            || Math.Abs(last.Pitch - now.Pitch) > .001f
            || Math.Abs(last.Distance - now.Distance) > .2f;
    }

    private void Apply(CameraRig rig, CameraRig.Saved from, CameraRig.Saved to, float t)
    {
        if (from.WasFree || to.WasFree)
        {
            // The free rig can interpolate an arbitrary eye pose, including at a mode boundary.
            var a = CameraPose(rig, from);
            var b = CameraPose(rig, to);
            rig.TakeOver(CameraState.Lerp(a with { IsFree = true }, b with { IsFree = true }, t), false);
            return;
        }
        float yaw = from.Yaw + MathF.IEEERemainder(to.Yaw - from.Yaw, MathF.Tau) * t;
        float distance = from.Distance * MathF.Pow(to.Distance / from.Distance, t);
        rig.Place(Vector2.Lerp(from.PivotXz, to.PivotXz, t), yaw, float.Lerp(from.Pitch, to.Pitch, t), distance, float.Lerp(from.PivotY, to.PivotY, t));
    }

    private static CameraState CameraPose(CameraRig rig, CameraRig.Saved pose)
    {
        if (pose.WasFree) return pose.Free;
        rig.Restore(pose);
        return rig.Current;
    }

    private void Reset()
    {
        original = null;
        originalFollow = null;
        setFollow = null;
        move = null;
    }
}
