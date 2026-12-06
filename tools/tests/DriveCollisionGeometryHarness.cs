using System;
using TS3MultiplayerObservation;

internal static class DriveCollisionGeometryHarness
{
    private static int sChecks;

    private static void Check(bool condition, string message)
    { ++sChecks; if (!condition) throw new Exception(message); }

    private static void Close(float actual, float expected, float tolerance, string message)
    { Check(Math.Abs(actual - expected) <= tolerance, message + " actual=" + actual + " expected=" + expected); }

    public static void Main()
    {
        DriveBody2D a = new DriveBody2D(0f, 0f, 1f, 0f, 0.95f, 2.05f);
        DriveBody2D b = new DriveBody2D(5f, 0f, 1f, 0f, 0.95f, 2.05f);
        DriveContact2D contact;
        Check(!DriveCollisionGeometry.TryContact(a, b, out contact), "separated sedans do not collide");
        b.X = 3.9f;
        Check(DriveCollisionGeometry.TryContact(a, b, out contact), "longitudinal overlap detected");
        Check(contact.NormalX > 0.99f && Math.Abs(contact.NormalZ) < 0.01f,
            "contact normal points from origin to target");
        Close(contact.Depth, 0.2f, 0.001f, "longitudinal depth");
        b.X = 0f; b.Z = 1.7f;
        Check(DriveCollisionGeometry.TryContact(a, b, out contact), "side contact detected");
        Check(contact.NormalZ > 0.99f, "side normal points toward target");
        b.X = 3.7f; b.Z = 1.6f; b.ForwardX = 0.7071068f; b.ForwardZ = 0.7071068f;
        Check(DriveCollisionGeometry.TryContact(a, b, out contact), "angled corner contact detected");

        b = new DriveBody2D(5f, 0f, 1f, 0f, 0.95f, 2.05f);
        bool sweptHit = false;
        for (float x = 0f; x <= 6f; x += 0.5f)
        { a.X = x; if (DriveCollisionGeometry.TryContact(a, b, out contact)) { sweptHit = true; break; } }
        Check(sweptHit && a.X < b.X, "half meter substeps catch impact before centers cross");

        contact = new DriveContact2D { NormalX = 1f, NormalZ = 0f, Depth = 0.2f };
        DriveImpulse2D impact = DriveCollisionGeometry.ResolveEqualMass(contact, 10f, 0f, 0f, 0f);
        Close(impact.AVelocityX + impact.BVelocityX, 10f, 0.001f, "equal mass momentum preserved");
        Check(impact.AVelocityX > 0f && impact.AVelocityX < 5f && impact.BVelocityX > 5f,
            "moving sedan pushes standing sedan with low bounce");
        Close(impact.BVelocityX - impact.AVelocityX, 1.2f, 0.001f, "low restitution");
        Check(impact.ACorrectionX < 0f,
            "origin correction moves out of overlap while target responds to echoed impulse");

        DriveContact2D reverse = new DriveContact2D { NormalX = -1f, NormalZ = 0f, Depth = 0.2f };
        impact = DriveCollisionGeometry.ResolveEqualMass(reverse, -10f, 0f, 0f, 0f);
        Check(impact.AVelocityX < 0f && impact.BVelocityX < -5f && impact.Strength > 0f,
            "moving origin pushes standing target regardless of its player ID");
        impact = DriveCollisionGeometry.ResolveEqualMass(contact, 10f, 4f, 0f, 0f);
        Check(impact.AVelocityZ < 4f && impact.BVelocityZ > 0f,
            "glancing impact transfers some lateral speed");
        float wireImpulseX = impact.BVelocityX, wireImpulseZ = impact.BVelocityZ;
        Close(10f - wireImpulseX, impact.AVelocityX, 0.001f,
            "one echoed impulse vector reproduces origin longitudinal velocity");
        Close(4f - wireImpulseZ, impact.AVelocityZ, 0.001f,
            "one echoed impulse vector reproduces origin lateral velocity");
        contact.Depth = 4f;
        impact = DriveCollisionGeometry.ResolveEqualMass(contact, 0f, 0f, 0f, 0f);
        Close((float)Math.Sqrt(impact.ACorrectionX * impact.ACorrectionX +
            impact.ACorrectionZ * impact.ACorrectionZ), 0.25f, 0.001f,
            "deep overlap correction is amortized to a quarter meter per step");
        impact = DriveCollisionGeometry.ResolveEqualMass(contact, -2f, 0f, 2f, 0f);
        Check(impact.Strength == 0f && impact.ACorrectionX < 0f,
            "separating overlap has correction without new impulse");

        DriveBody2D own = new DriveBody2D(0f, 0f, 1f, 0f, 0.95f, 2.05f);
        DriveBody2D struck = new DriveBody2D(3.9f, 0f, 1f, 0f, 0.95f, 2.05f);
        Close(DriveCollisionGeometry.ImpactYaw(own, struck, -4f, 0f), 0f, 0.0001f,
            "full front contact has no yaw from center-to-center displacement");
        struck.Z = 0.6f;
        float leftYaw = DriveCollisionGeometry.ImpactYaw(own, struck, -4f, 0f);
        Check(leftYaw < -0.1f && leftYaw > -0.9f,
            "off-center front contact turns the struck car gently");
        float gentleYaw = DriveCollisionGeometry.ImpactYaw(own, struck, -2f, 0f);
        Close(gentleYaw * 2f, leftYaw, 0.001f, "yaw scales with collision impulse");
        struck.Z = -0.6f;
        Close(DriveCollisionGeometry.ImpactYaw(own, struck, -4f, 0f), -leftYaw,
            0.001f, "mirrored front impact reverses yaw symmetrically");
        struck.Z = 1.5f;
        Close(DriveCollisionGeometry.ImpactYaw(own, struck, -20f, 0f), -0.9f,
            0.001f, "hard corner impact is capped");
        struck = new DriveBody2D(0f, 1.7f, 1f, 0f, 0.95f, 2.05f);
        Close(DriveCollisionGeometry.ImpactYaw(own, struck, 0f, -4f), 0f,
            0.0001f, "centered broadside impact has no yaw");
        struck.X = 0.6f;
        float sideYaw = DriveCollisionGeometry.ImpactYaw(own, struck, 0f, -4f);
        struck.X = -0.6f;
        Close(DriveCollisionGeometry.ImpactYaw(own, struck, 0f, -4f), -sideYaw,
            0.001f, "mirrored side impact reverses yaw");
        DriveBody2D turnedOwn = new DriveBody2D(0f, 0f, 0f, 1f, 0.95f, 2.05f);
        DriveBody2D turnedOther = new DriveBody2D(-0.6f, 3.9f, 0f, 1f, 0.95f, 2.05f);
        Close(DriveCollisionGeometry.ImpactYaw(turnedOwn, turnedOther, 0f, -4f),
            leftYaw, 0.001f, "yaw is independent of world heading");
        DriveBody2D north = new DriveBody2D(0f, 0f, 0f, 1f, 0.95f, 2.05f);
        DriveBody2D nose = new DriveBody2D(0f, 3.9f, 0f, 1f, 0.95f, 2.05f);
        float noseYaw = DriveCollisionGeometry.ImpactYaw(north, nose, 4f, 0f);
        Check(noseYaw > 0f, "sideways push at +Z nose gives positive yaw toward +X");
        nose.Z = -3.9f;
        Close(DriveCollisionGeometry.ImpactYaw(north, nose, 4f, 0f), -noseYaw,
            0.001f, "same push at -Z tail reverses yaw");
        struck = new DriveBody2D(10f, 0f, 1f, 0f, 0.95f, 2.05f);
        Close(DriveCollisionGeometry.ImpactYaw(own, struck, -4f, 0f), 0f,
            0.0001f, "non-contact has no yaw");
        DriveTerrainSample ground = new DriveTerrainSample();
        Check(DriveTerrainGeometry.Check(ground, 0f, 0.5f, true) == DriveTerrainBlock.None,
            "flat ground passes");
        ground.FrontLeft = ground.FrontRight = 0.45f;
        ground.RearLeft = ground.RearRight = -0.45f;
        Check(DriveTerrainGeometry.Check(ground, -0.1f, 0.5f, true) == DriveTerrainBlock.None,
            "ordinary uphill road passes");
        ground.FrontLeft = ground.FrontRight = 0.79f;
        ground.RearLeft = ground.RearRight = -0.79f;
        Check(DriveTerrainGeometry.Check(ground, 0f, 0.5f, true) == DriveTerrainBlock.None,
            "longitudinal grade at the calibrated limit passes");
        ground.FrontLeft = ground.FrontRight = 1f;
        ground.RearLeft = ground.RearRight = -1f;
        Check(DriveTerrainGeometry.Check(ground, 0f, 0.5f, true) == DriveTerrainBlock.LongitudinalGrade,
            "impossible mountain climb is blocked");
        ground.FrontLeft = ground.FrontRight = -2f;
        ground.RearLeft = ground.RearRight = 0f;
        Check(DriveTerrainGeometry.Check(ground, 0f, 0.5f, true) == DriveTerrainBlock.LongitudinalGrade,
            "cliff drop is blocked before the front wheels descend");
        ground.FrontLeft = ground.RearLeft = 0.7f;
        ground.FrontRight = ground.RearRight = -0.7f;
        Check(DriveTerrainGeometry.Check(ground, 0f, 0.5f, true) == DriveTerrainBlock.LateralGrade,
            "sideways rollover grade is blocked");
        ground = new DriveTerrainSample { Center = -1.2f };
        Check(DriveTerrainGeometry.Check(ground, 0f, 0.5f, true) == DriveTerrainBlock.CenterGap,
            "canyon under the center is blocked");
        ground = new DriveTerrainSample { Center = 0.5f, FrontLeft = 0.5f,
            FrontRight = 0.5f, RearLeft = 0.5f, RearRight = 0.5f };
        Check(DriveTerrainGeometry.Check(ground, 0f, 0.5f, true) == DriveTerrainBlock.AbruptStep,
            "abrupt ascent between substeps is blocked");
        ground.Center = ground.FrontLeft = ground.FrontRight = ground.RearLeft = ground.RearRight = -0.5f;
        Check(DriveTerrainGeometry.Check(ground, 0f, 0.5f, true) == DriveTerrainBlock.AbruptStep,
            "abrupt descent between substeps is blocked");
        ground.Center = ground.FrontLeft = ground.FrontRight = ground.RearLeft = ground.RearRight = 0.2f;
        Check(DriveTerrainGeometry.Check(ground, 0f, 0.1f, true) == DriveTerrainBlock.None,
            "small lot-to-street terrain transition passes");
        ground.Center = Single.NaN;
        Check(DriveTerrainGeometry.Check(ground, 0f, 0.5f, true) == DriveTerrainBlock.Invalid,
            "invalid terrain sample is rejected by pure geometry");
        ground = new DriveTerrainSample();
        Check(DriveTerrainGeometry.Check(ground, 0f, 0.5f, true) == DriveTerrainBlock.None &&
            DriveTerrainGeometry.CheckApproach(0f, 0f, 0f, -3f, -3f, -3f, 1.55f) ==
                DriveTerrainBlock.ApproachDrop,
            "future cliff is detected while the current footprint remains flat");
        Check(DriveTerrainGeometry.CheckApproach(0f, 0f, 0f, -0.35f, -0.35f, -0.35f, 1.55f) ==
            DriveTerrainBlock.None,
            "ordinary road descent passes the lookahead");
        Check(DriveTerrainGeometry.CheckApproach(0f, 0f, 0f, -1.1f, -1.1f, -1.1f, 2.3f) ==
            DriveTerrainBlock.None,
            "long gradual road slope passes the lookahead");
        Check(DriveTerrainGeometry.CheckApproach(0f, 0f, 0f, 2f, 2f, 2f, 1.55f) ==
            DriveTerrainBlock.ApproachRise,
            "abrupt mountain ascent is also detected while the current footprint is level");
        Check(DriveTerrainGeometry.CheckApproach(0f, 0f, 0f, -2f, 0f, 0f, 1.55f) ==
                DriveTerrainBlock.ApproachDrop &&
            DriveTerrainGeometry.CheckApproach(0f, 0f, 0f, 0f, 0f, -2f, 1.55f) ==
                DriveTerrainBlock.ApproachDrop,
            "either wheel-track corner can reveal a cliff");
        Check(DriveTerrainGeometry.CheckApproach(0f, 0f, 0f, 0f, -2f, 0f, 1.55f) ==
            DriveTerrainBlock.ApproachDrop,
            "narrow center gap ahead is detected");
        Check(DriveTerrainGeometry.CheckApproach(0f, 0f, 0f, 0f, 2f, 0f, 1.55f) ==
            DriveTerrainBlock.ApproachRise,
            "narrow rise under center also stops the car");
        Check(DriveTerrainGeometry.CheckRouteStrip(true, false, false, false, true) ==
            DriveTerrainBlock.ApproachUnroutable,
            "broad world terrain routing gap stops before its edge");
        Check(DriveTerrainGeometry.CheckRouteStrip(false, false, false, false, true) ==
            DriveTerrainBlock.None &&
            DriveTerrainGeometry.CheckRouteStrip(true, false, false, false, false) ==
            DriveTerrainBlock.None,
            "allow escape from routing gap and lot or road transitions");
        Check(DriveTerrainGeometry.CheckRouteStrip(true, false, true, false, true) ==
            DriveTerrainBlock.None &&
            DriveTerrainGeometry.CheckRouteStrip(true, true, false, false, true) ==
            DriveTerrainBlock.None,
            "narrow routing gap does not block the whole car");
        float tx, tz, sx, sz;
        Check(DriveTerrainGeometry.TryTravelBasis(0f, -5f, out tx, out tz, out sx, out sz) &&
            Math.Abs(tx) < 0.0001f && tz == -1f && sx == -1f && Math.Abs(sz) < 0.0001f,
            "reverse gear looks behind the car with wheel tracks swapped");
        Check(DriveTerrainGeometry.TryTravelBasis(5f, 0f, out tx, out tz, out sx, out sz) &&
            tx == 1f && Math.Abs(tz) < 0.0001f && Math.Abs(sx) < 0.0001f && sz == -1f,
            "lateral collision shove looks sideways along actual travel");
        Close(DriveTerrainGeometry.BodyExtent(0f, 1f, 0f, 1f), 2.05f, 0.0001f,
            "forward and reverse travel project the true front or rear body");
        Close(DriveTerrainGeometry.BodyExtent(0f, 1f, 0f, -1f), 2.05f, 0.0001f,
            "reverse uses the rear bumper extent");
        Close(DriveTerrainGeometry.BodyExtent(0f, 1f, 1f, 0f), 0.95f, 0.0001f,
            "sideways shove uses the true side body extent");
        Check(DriveTerrainGeometry.BodyExtent(0f, 1f, 1f, 1f) > 2.05f,
            "diagonal travel includes the projected body corner");
        Check(DriveTerrainGeometry.CheckApproach(0f, 0f, 0f, Single.NaN, -2f, -2f, 1.55f) ==
            DriveTerrainBlock.None,
            "unavailable lookahead terrain fails open");
        Close(DriveTerrainGeometry.SafeApproachSpeed(3.75f, 2.05f), 0f, 0.0001f,
            "car stops 1.7 m before either hazard beyond its front bumper");
        Check(DriveTerrainGeometry.SafeApproachSpeed(5f, 2.05f) <
            DriveTerrainGeometry.SafeApproachSpeed(12f, 2.05f) &&
            DriveTerrainGeometry.SafeApproachSpeed(20f, 2.05f) == 15f,
            "ledge speed cap tightens smoothly and respects the road speed cap");
        for (int terrainSign = -1; terrainSign <= 1; terrainSign += 2)
        for (int gearSign = -1; gearSign <= 1; gearSign += 2)
        {
            float signedHeight = terrainSign * 2f;
            DriveTerrainBlock expected = terrainSign < 0 ?
                DriveTerrainBlock.ApproachDrop : DriveTerrainBlock.ApproachRise;
            float direction = gearSign;
            float extent = DriveTerrainGeometry.BodyExtent(0f, direction, 0f, 1f);
            float stripDistance = extent + 1.7f;
            Check(DriveTerrainGeometry.CheckApproach(0f, 0f, 0f, signedHeight,
                    signedHeight, signedHeight, 1.55f) == expected &&
                DriveTerrainGeometry.SafeApproachSpeed(stripDistance, extent) == 0f &&
                stripDistance - extent >= 1.5f,
                "minimum bumper clearance holds for rise/drop in forward/reverse " +
                    terrainSign + "/" + gearSign);
        }
        Close(DriveTerrainGeometry.LongitudinalGrade(0.29f, -0.29f), 0.2f,
            0.0001f, "front and rear heights define signed grade");
        Close(DriveTerrainGeometry.AdvanceSpeed(4f, 0.1f, true, false, 0f), 4.5f,
            0.0001f, "flat forward acceleration stays identical");
        Close(DriveTerrainGeometry.AdvanceSpeed(-2f, 0.1f, false, true, 0f), -2.3f,
            0.0001f, "flat reverse acceleration stays identical");
        Close(DriveTerrainGeometry.AdvanceSpeed(4f, 0.1f, false, false, 0f), 3.756f,
            0.0001f, "flat coast stays identical");
        Check(DriveTerrainGeometry.AdvanceSpeed(4f, 0.1f, true, false, 0.2f) <
            DriveTerrainGeometry.AdvanceSpeed(4f, 0.1f, true, false, 0f),
            "forward climb slows acceleration");
        Check(DriveTerrainGeometry.AdvanceSpeed(4f, 0.1f, true, false, -0.2f) >
            DriveTerrainGeometry.AdvanceSpeed(4f, 0.1f, true, false, 0f),
            "forward descent helps acceleration");
        Check(DriveTerrainGeometry.AdvanceSpeed(-2f, 0.1f, false, true, 0.2f) <
            DriveTerrainGeometry.AdvanceSpeed(-2f, 0.1f, false, true, 0f),
            "reverse descent helps acceleration");
        Check(DriveTerrainGeometry.AdvanceSpeed(-2f, 0.1f, false, true, -0.2f) >
            DriveTerrainGeometry.AdvanceSpeed(-2f, 0.1f, false, true, 0f),
            "reverse climb slows acceleration");
        Check(DriveTerrainGeometry.AdvanceSpeed(4f, 0.1f, false, true, -0.55f) < 4f &&
            DriveTerrainGeometry.AdvanceSpeed(-4f, 0.1f, true, false, 0.55f) > -4f,
            "opposite pedal braking dominates grade in both directions");
        Check(DriveTerrainGeometry.AdvanceSpeed(0f, 0.1f, false, false, 0.55f) == 0f &&
            DriveTerrainGeometry.AdvanceSpeed(0f, 0.1f, false, false, -0.55f) == 0f,
            "parked car does not roll without input");
        Check(DriveTerrainGeometry.AdvanceSpeed(14.9f, 1f, true, false, -0.55f) == 15f &&
            DriveTerrainGeometry.AdvanceSpeed(-4.9f, 1f, false, true, 0.55f) == -5f,
            "grade never breaks forward or reverse speed caps");
        DriveStaticResponse2D wall = DriveCollisionGeometry.ResolveStaticObstacle(10f, 0f, -1f, 0f, true);
        Close(wall.VelocityX, -0.9f, 0.0001f, "strong head-on wall hit has small delayed recoil");
        Close(wall.ImpactSpeed, 10f, 0.0001f, "wall impact reports closing speed");
        wall = DriveCollisionGeometry.ResolveStaticObstacle(10f, 0f, -0.12f, 0f, true);
        Close(wall.ImpactSpeed, 10f, 0.0001f, "short movement step still reports a placement impact");
        Close(wall.VelocityX, -0.9f, 0.0001f, "short movement step still rebounds");
        wall = DriveCollisionGeometry.ResolveStaticObstacle(10f, 4f, -1f, 0f, true);
        Close(wall.VelocityZ, 2.72f, 0.0001f, "wall preserves damped tangential slide");
        Check(wall.VelocityX < 0f, "wall response never keeps an inward normal velocity");
        wall = DriveCollisionGeometry.ResolveStaticObstacle(2f, 0f, -1f, 0f, true);
        Close(wall.VelocityX, 0f, 0.0001f, "low-speed contact does not bounce");
        wall = DriveCollisionGeometry.ResolveStaticObstacle(10f, 4f, -1f, 0f, false);
        Close(wall.VelocityX, 0f, 0.0001f, "repeat contact cannot accumulate a second rebound");
        Close(wall.VelocityZ, 2.72f, 0.0001f, "repeat contact can still slide tangentially");
        wall = DriveCollisionGeometry.ResolveStaticObstacle(-2f, 1f, -1f, 0f, true);
        Close(wall.VelocityX, -2f, 0.0001f, "motion already leaving wall is preserved");
        Console.WriteLine("DriveCollisionGeometryHarness: " + sChecks + " checks passed");
    }
}
