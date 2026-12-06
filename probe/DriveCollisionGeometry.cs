using System;

namespace TS3MultiplayerObservation
{
    internal struct DriveBody2D
    {
        public float X, Z, ForwardX, ForwardZ, HalfWidth, HalfLength;

        public DriveBody2D(float x, float z, float forwardX, float forwardZ,
            float halfWidth, float halfLength)
        {
            X = x; Z = z; ForwardX = forwardX; ForwardZ = forwardZ;
            HalfWidth = halfWidth; HalfLength = halfLength;
        }
    }

    internal struct DriveContact2D
    {
        public float NormalX, NormalZ, Depth;
    }

    internal struct DriveImpulse2D
    {
        public float AVelocityX, AVelocityZ, BVelocityX, BVelocityZ;
        public float ACorrectionX, ACorrectionZ;
        public float Strength;
    }

    internal struct DriveStaticResponse2D
    {
        public float VelocityX, VelocityZ, ImpactSpeed;
    }

    internal struct DriveTerrainSample
    {
        public float Center, FrontLeft, FrontRight, RearLeft, RearRight;
    }

    internal enum DriveTerrainBlock
    {
        None, Invalid, LongitudinalGrade, LateralGrade, CenterGap, AbruptStep,
        ApproachDrop, ApproachRise, ApproachUnroutable
    }

    internal static class DriveTerrainGeometry
    {
        public const float CarHalfWidth = 0.95f, CarHalfLength = 2.05f;
        private static bool Finite(float value)
        { return !Single.IsNaN(value) && !Single.IsInfinity(value); }

        public static float LongitudinalGrade(float frontHeight, float rearHeight)
        {
            if (!Finite(frontHeight) || !Finite(rearHeight)) return 0f;
            return Math.Max(-0.55f, Math.Min(0.55f, (frontHeight - rearHeight) / 2.9f));
        }

        public static float AdvanceSpeed(float speed, float dt, bool accelerate, bool brake, float grade)
        {
            if (!Finite(speed) || !Finite(dt) || dt <= 0f) return speed;
            if (!Finite(grade)) grade = 0f;
            // Preserve the established flat-ground response. Grade contributes
            // at most 2.75 m/s², so the 10 m/s² opposite-pedal braking wins.
            float gravity = -Math.Max(-0.55f, Math.Min(0.55f, grade)) * 5f;
            float next;
            if (accelerate && !brake)
                next = speed < 0f ? Math.Min(0f, speed + (10f + gravity) * dt) :
                    speed + (5f + gravity) * dt;
            else if (brake && !accelerate)
                next = speed > 0f ? Math.Max(0f, speed + (-10f + gravity) * dt) :
                    speed + (-3f + gravity) * dt;
            else
            {
                if (speed == 0f) return 0f;
                float coast = 2.2f + 0.06f * Math.Abs(speed);
                next = speed > 0f ? Math.Max(0f, speed + (-coast + gravity) * dt) :
                    Math.Min(0f, speed + (coast + gravity) * dt);
            }
            return Math.Max(-5f, Math.Min(15f, next));
        }

        public static DriveTerrainBlock Check(DriveTerrainSample sample, float previousCenter,
            float horizontalStep, bool checkStep)
        {
            if (!Finite(sample.Center) || !Finite(sample.FrontLeft) || !Finite(sample.FrontRight) ||
                !Finite(sample.RearLeft) || !Finite(sample.RearRight) ||
                (checkStep && (!Finite(previousCenter) || !Finite(horizontalStep))))
                return DriveTerrainBlock.Invalid;
            const float wheelbase = 2.9f, track = 1.6f;
            float leftGrade = Math.Abs(sample.FrontLeft - sample.RearLeft) / wheelbase;
            float rightGrade = Math.Abs(sample.FrontRight - sample.RearRight) / wheelbase;
            if (Math.Max(leftGrade, rightGrade) > 0.55f)
                return DriveTerrainBlock.LongitudinalGrade;
            float frontGrade = Math.Abs(sample.FrontLeft - sample.FrontRight) / track;
            float rearGrade = Math.Abs(sample.RearLeft - sample.RearRight) / track;
            if (Math.Max(frontGrade, rearGrade) > 0.42f)
                return DriveTerrainBlock.LateralGrade;
            float wheelAverage = (sample.FrontLeft + sample.FrontRight +
                sample.RearLeft + sample.RearRight) * 0.25f;
            if (Math.Abs(sample.Center - wheelAverage) > 0.9f)
                return DriveTerrainBlock.CenterGap;
            if (checkStep)
            {
                float rise = Math.Abs(sample.Center - previousCenter);
                if (rise > 0.4f && rise / Math.Max(0.5f, horizontalStep) > 0.8f)
                    return DriveTerrainBlock.AbruptStep;
            }
            return DriveTerrainBlock.None;
        }

        // Samples are terrain strips perpendicular to the actual travel vector. A
        // sharp loss at either wheel track or under the center predicts a ledge
        // while the car's current four-wheel footprint can still be level.
        public static DriveTerrainBlock CheckApproach(float nearLeft, float nearCenter, float nearRight,
            float farLeft, float farCenter, float farRight, float spacing)
        {
            if (!Finite(nearLeft) || !Finite(nearCenter) || !Finite(nearRight) ||
                !Finite(farLeft) || !Finite(farCenter) || !Finite(farRight) ||
                !Finite(spacing) || spacing <= 0f) return DriveTerrainBlock.None;
            float largestDrop = Math.Max(nearLeft - farLeft,
                Math.Max(nearCenter - farCenter, nearRight - farRight));
            if (largestDrop >= 0.9f && largestDrop / spacing > 0.55f)
                return DriveTerrainBlock.ApproachDrop;
            float largestRise = Math.Max(farLeft - nearLeft,
                Math.Max(farCenter - nearCenter, farRight - nearRight));
            return largestRise >= 0.9f && largestRise / spacing > 0.55f ?
                DriveTerrainBlock.ApproachRise : DriveTerrainBlock.None;
        }

        // A broad, static terrain routing gap is a useful extra signal near
        // world boundaries. Narrow gaps and roads must remain driveable.
        public static DriveTerrainBlock CheckRouteStrip(bool originRoutable,
            bool farCenterRoutable, bool farLeftRoutable, bool farRightRoutable,
            bool farWorldTerrain)
        {
            return originRoutable && farWorldTerrain && !farCenterRoutable &&
                !farLeftRoutable && !farRightRoutable ?
                DriveTerrainBlock.ApproachUnroutable : DriveTerrainBlock.None;
        }

        public static float SafeApproachSpeed(float hazardDistance, float bodyExtent)
        {
            if (!Finite(hazardDistance) || !Finite(bodyExtent) || bodyExtent < 0f) return 15f;
            // Stop 1.7 m before the hazard after accounting for the front bumper.
            // hazardDistance is the near side of the first unsafe sample interval,
            // so the interval width makes this estimate conservative.
            float clearance = Math.Max(0f, hazardDistance - bodyExtent - 1.7f);
            return Math.Min(15f, (float)Math.Sqrt(16f * clearance));
        }

        public static float BodyExtent(float headingX, float headingZ,
            float travelX, float travelZ)
        {
            if (!Finite(headingX) || !Finite(headingZ) ||
                !Finite(travelX) || !Finite(travelZ)) return 0f;
            float headingLength = (float)Math.Sqrt(headingX * headingX + headingZ * headingZ);
            float travelLength = (float)Math.Sqrt(travelX * travelX + travelZ * travelZ);
            if (headingLength < 0.5f || travelLength < 0.01f) return 0f;
            float fx = headingX / headingLength, fz = headingZ / headingLength;
            float tx = travelX / travelLength, tz = travelZ / travelLength;
            return CarHalfLength * Math.Abs(fx * tx + fz * tz) +
                CarHalfWidth * Math.Abs(fz * tx - fx * tz);
        }

        public static bool TryTravelBasis(float travelX, float travelZ,
            out float forwardX, out float forwardZ, out float sideX, out float sideZ)
        {
            forwardX = forwardZ = sideX = sideZ = 0f;
            if (!Finite(travelX) || !Finite(travelZ)) return false;
            float length = (float)Math.Sqrt(travelX * travelX + travelZ * travelZ);
            if (length < 0.01f) return false;
            forwardX = travelX / length;
            forwardZ = travelZ / length;
            sideX = forwardZ;
            sideZ = -forwardX;
            return true;
        }
    }

    internal static class DriveCollisionGeometry
    {
        public static DriveStaticResponse2D ResolveStaticObstacle(float velocityX, float velocityZ,
            float outwardX, float outwardZ, bool allowBounce)
        {
            DriveStaticResponse2D result = new DriveStaticResponse2D();
            if (Single.IsNaN(velocityX) || Single.IsInfinity(velocityX) ||
                Single.IsNaN(velocityZ) || Single.IsInfinity(velocityZ)) return result;
            float length = (float)Math.Sqrt(outwardX * outwardX + outwardZ * outwardZ);
            // Placement and tree contacts can supply the opposite of a short
            // movement step rather than a unit surface normal.
            if (length < 0.0001f || Single.IsNaN(length) || Single.IsInfinity(length)) return result;
            float nx = outwardX / length, nz = outwardZ / length;
            float normalSpeed = velocityX * nx + velocityZ * nz;
            if (normalSpeed >= 0f)
            { result.VelocityX = velocityX; result.VelocityZ = velocityZ; return result; }
            result.ImpactSpeed = -normalSpeed;
            float bounce = allowBounce && result.ImpactSpeed >= 3f ?
                Math.Min(1.2f, result.ImpactSpeed * 0.09f) : 0f;
            result.VelocityX = (velocityX - normalSpeed * nx) * 0.68f + bounce * nx;
            result.VelocityZ = (velocityZ - normalSpeed * nz) * 0.68f + bounce * nz;
            return result;
        }

        private struct Point2D
        {
            public float X, Z;
            public Point2D(float x, float z) { X = x; Z = z; }
        }

        private static float Dot(float ax, float az, float bx, float bz)
        { return ax * bx + az * bz; }

        private static int ClipFace(Point2D[] input, int count, Point2D[] output,
            DriveBody2D body, float axisX, float axisZ, float limit)
        {
            int result = 0;
            for (int i = 0; i < count; i++)
            {
                Point2D a = input[i], b = input[(i + 1) % count];
                float da = Dot(a.X - body.X, a.Z - body.Z, axisX, axisZ) - limit;
                float db = Dot(b.X - body.X, b.Z - body.Z, axisX, axisZ) - limit;
                if (da <= 0f) output[result++] = a;
                if ((da < 0f && db > 0f) || (da > 0f && db < 0f))
                {
                    float t = da / (da - db);
                    output[result++] = new Point2D(a.X + (b.X - a.X) * t,
                        a.Z + (b.Z - a.Z) * t);
                }
            }
            return result;
        }

        // Returns the angular velocity change caused by the velocity impulse applied to own.
        // The overlap polygon supplies the contact patch center; center-to-center would turn
        // a sedan even when another sedan strikes its whole front face symmetrically.
        public static float ImpactYaw(DriveBody2D own, DriveBody2D other,
            float impulseX, float impulseZ)
        {
            DriveContact2D contact;
            if (!TryContact(own, other, out contact) ||
                Single.IsNaN(impulseX) || Single.IsInfinity(impulseX) ||
                Single.IsNaN(impulseZ) || Single.IsInfinity(impulseZ)) return 0f;
            float magnitude = (float)Math.Sqrt(impulseX * impulseX + impulseZ * impulseZ);
            if (magnitude < 0.01f) return 0f;
            float ownScale = 1f / (float)Math.Sqrt(own.ForwardX * own.ForwardX + own.ForwardZ * own.ForwardZ);
            float otherScale = 1f / (float)Math.Sqrt(other.ForwardX * other.ForwardX + other.ForwardZ * other.ForwardZ);
            own.ForwardX *= ownScale; own.ForwardZ *= ownScale;
            other.ForwardX *= otherScale; other.ForwardZ *= otherScale;
            float forwardX = other.ForwardX, forwardZ = other.ForwardZ;
            float sideX = forwardZ, sideZ = -forwardX;
            Point2D[] polygon = new Point2D[16], scratch = new Point2D[16];
            polygon[0] = new Point2D(other.X + forwardX * other.HalfLength + sideX * other.HalfWidth,
                other.Z + forwardZ * other.HalfLength + sideZ * other.HalfWidth);
            polygon[1] = new Point2D(other.X - forwardX * other.HalfLength + sideX * other.HalfWidth,
                other.Z - forwardZ * other.HalfLength + sideZ * other.HalfWidth);
            polygon[2] = new Point2D(other.X - forwardX * other.HalfLength - sideX * other.HalfWidth,
                other.Z - forwardZ * other.HalfLength - sideZ * other.HalfWidth);
            polygon[3] = new Point2D(other.X + forwardX * other.HalfLength - sideX * other.HalfWidth,
                other.Z + forwardZ * other.HalfLength - sideZ * other.HalfWidth);
            int count = 4;
            float ownSideX = own.ForwardZ, ownSideZ = -own.ForwardX;
            count = ClipFace(polygon, count, scratch, own, own.ForwardX, own.ForwardZ, own.HalfLength);
            count = ClipFace(scratch, count, polygon, own, -own.ForwardX, -own.ForwardZ, own.HalfLength);
            count = ClipFace(polygon, count, scratch, own, ownSideX, ownSideZ, own.HalfWidth);
            count = ClipFace(scratch, count, polygon, own, -ownSideX, -ownSideZ, own.HalfWidth);
            if (count < 3) return 0f;
            float area2 = 0f, centroidX = 0f, centroidZ = 0f;
            for (int i = 0; i < count; i++)
            {
                Point2D a = polygon[i], b = polygon[(i + 1) % count];
                float cross = (a.X - own.X) * (b.Z - own.Z) -
                    (b.X - own.X) * (a.Z - own.Z);
                area2 += cross;
                centroidX += (a.X + b.X - 2f * own.X) * cross;
                centroidZ += (a.Z + b.Z - 2f * own.Z) * cross;
            }
            if (Math.Abs(area2) < 0.0001f) return 0f;
            centroidX /= 3f * area2;
            centroidZ /= 3f * area2;
            // Manual driving's positive yaw rotates +Z toward +X.
            float torque = centroidZ * impulseX - centroidX * impulseZ;
            float inertiaPerMass = (own.HalfLength * own.HalfLength +
                own.HalfWidth * own.HalfWidth) / 3f;
            float yaw = 0.55f * torque / inertiaPerMass;
            return Math.Max(-0.9f, Math.Min(0.9f, yaw));
        }

        private static float ProjectionRadius(DriveBody2D body, float axisX, float axisZ)
        {
            float sideX = body.ForwardZ, sideZ = -body.ForwardX;
            return Math.Abs(Dot(axisX, axisZ, body.ForwardX, body.ForwardZ)) * body.HalfLength +
                Math.Abs(Dot(axisX, axisZ, sideX, sideZ)) * body.HalfWidth;
        }

        private static bool TestAxis(DriveBody2D a, DriveBody2D b, float dx, float dz,
            float axisX, float axisZ, ref float smallest, ref DriveContact2D contact)
        {
            float projection = Dot(dx, dz, axisX, axisZ);
            float depth = ProjectionRadius(a, axisX, axisZ) +
                ProjectionRadius(b, axisX, axisZ) - Math.Abs(projection);
            if (depth <= 0f) return false;
            if (depth < smallest)
            {
                smallest = depth;
                contact.NormalX = projection >= 0f ? axisX : -axisX;
                contact.NormalZ = projection >= 0f ? axisZ : -axisZ;
            }
            return true;
        }

        public static bool TryContact(DriveBody2D a, DriveBody2D b, out DriveContact2D contact)
        {
            contact = new DriveContact2D();
            float al = a.ForwardX * a.ForwardX + a.ForwardZ * a.ForwardZ;
            float bl = b.ForwardX * b.ForwardX + b.ForwardZ * b.ForwardZ;
            if (al < 0.5f || bl < 0.5f || a.HalfWidth <= 0f || b.HalfWidth <= 0f ||
                a.HalfLength <= 0f || b.HalfLength <= 0f) return false;
            float aScale = 1f / (float)Math.Sqrt(al), bScale = 1f / (float)Math.Sqrt(bl);
            a.ForwardX *= aScale; a.ForwardZ *= aScale;
            b.ForwardX *= bScale; b.ForwardZ *= bScale;
            float dx = b.X - a.X, dz = b.Z - a.Z;
            float smallest = Single.MaxValue;
            if (!TestAxis(a, b, dx, dz, a.ForwardX, a.ForwardZ, ref smallest, ref contact) ||
                !TestAxis(a, b, dx, dz, a.ForwardZ, -a.ForwardX, ref smallest, ref contact) ||
                !TestAxis(a, b, dx, dz, b.ForwardX, b.ForwardZ, ref smallest, ref contact) ||
                !TestAxis(a, b, dx, dz, b.ForwardZ, -b.ForwardX, ref smallest, ref contact)) return false;
            contact.Depth = smallest;
            return true;
        }

        public static DriveImpulse2D ResolveEqualMass(DriveContact2D contact,
            float aVelocityX, float aVelocityZ, float bVelocityX, float bVelocityZ)
        {
            DriveImpulse2D result = new DriveImpulse2D
            {
                AVelocityX = aVelocityX, AVelocityZ = aVelocityZ,
                BVelocityX = bVelocityX, BVelocityZ = bVelocityZ
            };
            float nx = contact.NormalX, nz = contact.NormalZ;
            float closing = Dot(bVelocityX - aVelocityX, bVelocityZ - aVelocityZ, nx, nz);
            if (closing < 0f)
            {
                const float restitution = 0.12f, friction = 0.35f;
                float impulse = -(1f + restitution) * closing * 0.5f;
                result.AVelocityX -= nx * impulse; result.AVelocityZ -= nz * impulse;
                result.BVelocityX += nx * impulse; result.BVelocityZ += nz * impulse;
                float tangentX = -nz, tangentZ = nx;
                float tangentSpeed = Dot(result.BVelocityX - result.AVelocityX,
                    result.BVelocityZ - result.AVelocityZ, tangentX, tangentZ);
                float tangentImpulse = Math.Max(-impulse * friction,
                    Math.Min(impulse * friction, -tangentSpeed * 0.5f));
                result.AVelocityX -= tangentX * tangentImpulse;
                result.AVelocityZ -= tangentZ * tangentImpulse;
                result.BVelocityX += tangentX * tangentImpulse;
                result.BVelocityZ += tangentZ * tangentImpulse;
                result.Strength = impulse;
            }
            float separation = Math.Min(0.25f, Math.Max(0f, contact.Depth - 0.03f) * 0.35f);
            result.ACorrectionX = -nx * separation;
            result.ACorrectionZ = -nz * separation;
            return result;
        }
    }
}
