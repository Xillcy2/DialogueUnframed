using System;

namespace DialogueUnframed;

/// <summary>Angle helpers for the facing turn and the camera swing. Yaw convention as the game's: radians, 0 along +Z, atan2(x, z).</summary>
internal static class FacingMath
{
    public const float Degree = MathF.PI / 180;

    /// <summary>The angle wrapped into (-π, π].</summary>
    public static float Wrap(float a)
    {
        float r = MathF.IEEERemainder(a, MathF.Tau);
        return r <= -MathF.PI ? r + MathF.Tau : r;
    }

    /// <summary>The yaw that faces from one point to another (the game's <c>DialogueOrders.Face</c> formula).</summary>
    public static float YawTo(float fromX, float fromZ, float toX, float toZ) => MathF.Atan2(toX - fromX, toZ - fromZ);

    /// <summary>Two points on one spot, where the game leaves the facing unchanged.</summary>
    public static bool SameSpot(float ax, float az, float bx, float bz) => (bx - ax) * (bx - ax) + (bz - az) * (bz - az) <= 1e-4f;

    /// <summary>
    /// The camera yaw that shows the speaker's face: the camera's own when it is within <paramref name="limit"/> of the speaker's facing, else
    /// the speaker's facing ± limit on the camera's side (the shorter swing; exactly behind takes the + side).
    /// </summary>
    public static float ShotYaw(float cameraYaw, float speakerYaw, float limit)
    {
        float off = Wrap(cameraYaw - speakerYaw);
        if (MathF.Abs(off) <= limit) return cameraYaw;
        return Wrap(speakerYaw + (off >= 0 ? limit : -limit));
    }

    /// <summary>The drawn body is within <paramref name="tolerance"/> of the facing (NaN: no drawn facing, the game draws the facing).</summary>
    public static bool Settled(float drawYaw, float yaw, float tolerance) =>
        float.IsNaN(drawYaw) || MathF.Abs(Wrap(drawYaw - yaw)) <= tolerance;
}
