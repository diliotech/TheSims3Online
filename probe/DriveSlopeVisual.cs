using System;
using Sims3.SimIFace;

namespace TS3MultiplayerObservation
{
    // Pure transform construction. The caller samples terrain and is the sole
    // writer of either this full transform or the usual flat position/forward.
    internal static class DriveSlopeVisual
    {
        private const float HalfWheelbase = 1.45f, HalfTrack = 0.8f;

        private static bool Finite(float value)
        { return !Single.IsNaN(value) && !Single.IsInfinity(value); }

        private static float Dot(Vector3 a, Vector3 b)
        { return a.x * b.x + a.y * b.y + a.z * b.z; }

        private static Vector3 Cross(Vector3 a, Vector3 b)
        { return new Vector3(a.y * b.z - a.z * b.y, a.z * b.x - a.x * b.z, a.x * b.y - a.y * b.x); }

        private static bool Normalize(ref Vector3 vector)
        {
            float square = Dot(vector, vector);
            if (!Finite(square) || square < 0.0001f) return false;
            float inverse = 1f / (float)Math.Sqrt(square);
            vector = new Vector3(vector.x * inverse, vector.y * inverse, vector.z * inverse);
            return true;
        }

        private static Vector3 Basis(Vector4 vector)
        { return new Vector3(vector.x, vector.y, vector.z); }

        internal static bool NeedsFlatReset(Matrix44 existing)
        {
            Vector3 up = Basis(existing.up);
            return Normalize(ref up) && Math.Abs(up.x) + Math.Abs(up.z) > 0.0005f;
        }

        internal static bool TryBuild(Matrix44 existing, Vector3 position, Vector3 heading,
            float frontLeft, float frontRight, float rearLeft, float rearRight,
            out Matrix44 result, out float forwardGrade, out float sideGrade, out float noseAlignment,
            float suspensionPitch = 0f, float suspensionRoll = 0f)
        {
            result = existing;
            forwardGrade = sideGrade = noseAlignment = 0f;
            if (!Finite(position.x) || !Finite(position.y) || !Finite(position.z) ||
                !Finite(frontLeft) || !Finite(frontRight) || !Finite(rearLeft) || !Finite(rearRight)) return false;
            Vector3 noseHorizontal = new Vector3(heading.x, 0f, heading.z);
            if (!Normalize(ref noseHorizontal)) return false;
            Vector3 sideHorizontal = new Vector3(noseHorizontal.z, 0f, -noseHorizontal.x);
            forwardGrade = (frontLeft + frontRight - rearLeft - rearRight) / (4f * HalfWheelbase);
            sideGrade = (frontLeft + rearLeft - frontRight - rearRight) / (4f * HalfTrack);
            if (Math.Abs(forwardGrade) < 0.008f && Math.Abs(sideGrade) < 0.008f &&
                suspensionPitch == 0f && suspensionRoll == 0f) return false;
            if (Math.Abs(forwardGrade) > 0.55f || Math.Abs(sideGrade) > 0.42f) return false;
            float visualGrade = forwardGrade + suspensionPitch;
            float visualSide = sideGrade + suspensionRoll;
            Vector3 normal = new Vector3(-visualGrade * noseHorizontal.x - visualSide * sideHorizontal.x,
                1f, -visualGrade * noseHorizontal.z - visualSide * sideHorizontal.z);
            if (!Normalize(ref normal)) return false;
            Vector3 nose = new Vector3(noseHorizontal.x - normal.x * Dot(noseHorizontal, normal),
                -normal.y * Dot(noseHorizontal, normal),
                noseHorizontal.z - normal.z * Dot(noseHorizontal, normal));
            if (!Normalize(ref nose)) return false;

            // `existing` is a stable calibration matrix captured before slope
            // updates. Reusing the last rendered matrix feeds game-side rounding
            // back into scale, and choosing the closest axis can swap nose/right
            // during a turn. A carSedan's nose is always its +At axis.
            Vector3 oldRight = Basis(existing.right), oldUp = Basis(existing.up), oldAt = Basis(existing.at);
            float rightScale = (float)Math.Sqrt(Dot(oldRight, oldRight));
            float upScale = (float)Math.Sqrt(Dot(oldUp, oldUp));
            float atScale = (float)Math.Sqrt(Dot(oldAt, oldAt));
            if (!Finite(rightScale) || !Finite(upScale) || !Finite(atScale) ||
                rightScale < 0.01f || upScale < 0.01f || atScale < 0.01f) return false;
            float determinant = Dot(Cross(oldRight, oldUp), oldAt);
            if (!Finite(determinant) || Math.Abs(determinant) < rightScale * upScale * atScale * 0.3f) return false;
            float handedness = determinant < 0f ? -1f : 1f;
            noseAlignment = 1f;
            Vector3 up = oldUp.y < 0f ? new Vector3(-normal.x, -normal.y, -normal.z) : normal;
            Vector3 at = nose;
            Vector3 right = Cross(up, at);
            right = new Vector3(right.x * handedness, right.y * handedness, right.z * handedness);
            result.right = new Vector4(right.x * rightScale, right.y * rightScale, right.z * rightScale, existing.right.w);
            result.up = new Vector4(up.x * upScale, up.y * upScale, up.z * upScale, existing.up.w);
            result.at = new Vector4(at.x * atScale, at.y * atScale, at.z * atScale, existing.at.w);
            result.pos = new Vector4(position.x, position.y, position.z, existing.pos.w);
            return true;
        }
    }
}
