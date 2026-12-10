// Offline check of Dialogue Unframed's angle math. Built by build.py together with ../FacingMath.cs; exit code = failures.
using System;
using DialogueUnframed;

int failures = 0;
const float D = MathF.PI / 180;
void Near(string name, float got, float want)
{
    // The error is measured without FacingMath, so a broken Wrap cannot pass every angle case.
    float err = MathF.Abs(MathF.IEEERemainder(got - want, MathF.Tau));
    bool ok = err < 0.01f * D;
    if (!ok) failures++;
    Console.WriteLine($"{(ok ? "PASS" : "FAIL")} {name}: got {got / D:0.###} deg, want {want / D:0.###} deg");
}
void Is(string name, bool got, bool want)
{
    if (got != want) failures++;
    Console.WriteLine($"{(got == want ? "PASS" : "FAIL")} {name}: {got}");
}

Near("wrap 190", FacingMath.Wrap(190 * D), -170 * D);
Near("wrap -190", FacingMath.Wrap(-190 * D), 170 * D);
Is("wrap 180 is +180", FacingMath.Wrap(MathF.PI) > 0, true);
Is("wrap -180 is +180", FacingMath.Wrap(-MathF.PI) > 0, true);
Is("wrap 540 in range", FacingMath.Wrap(540 * D) is > -MathF.PI and <= MathF.PI, true);
Near("yaw to +Z", FacingMath.YawTo(0, 0, 0, 10), 0);
Near("yaw to +X", FacingMath.YawTo(0, 0, 10, 0), 90 * D);
Is("same spot", FacingMath.SameSpot(1, 1, 1.005f, 1), true);
Is("not same spot", FacingMath.SameSpot(1, 1, 2, 1), false);

float limit = 60 * D;
Near("inside keeps camera", FacingMath.ShotYaw(40 * D, 0, limit), 40 * D);
Near("just inside keeps", FacingMath.ShotYaw(59.9f * D, 0, limit), 59.9f * D);
Near("just outside clamps +", FacingMath.ShotYaw(60.1f * D, 0, limit), 60 * D);
Near("behind right clamps +", FacingMath.ShotYaw(150 * D, 0, limit), 60 * D);
Near("behind left clamps -", FacingMath.ShotYaw(-150 * D, 0, limit), -60 * D);
Near("exactly behind takes +", FacingMath.ShotYaw(MathF.PI, 0, limit), 60 * D);
Near("wraps past 180", FacingMath.ShotYaw(-100 * D, 170 * D, limit), -130 * D);   // off = +90 deg: 170 + 60 = 230 = -130
Near("speaker near -180", FacingMath.ShotYaw(0, -170 * D, limit), -110 * D);      // off = +170 deg: -170 + 60 = -110
Near("inside across 180", FacingMath.ShotYaw(-170 * D, 170 * D, limit), -170 * D);  // off = +20 deg: camera kept

Is("settled within", FacingMath.Settled(5 * D, 0, 10 * D), true);
Is("not settled", FacingMath.Settled(20 * D, 0, 10 * D), false);
Is("settled across 180", FacingMath.Settled(175 * D, -178 * D, 10 * D), true);
Is("NaN drawn counts as settled", FacingMath.Settled(float.NaN, 1, 10 * D), true);

Console.WriteLine(failures == 0 ? "ALL PASS" : $"{failures} FAILED");
return failures;
