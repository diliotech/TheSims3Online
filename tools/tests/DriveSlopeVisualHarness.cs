using System;
using TS3MultiplayerObservation;
using Sims3.SimIFace;

namespace Sims3.SimIFace
{
    public struct Vector3
    {
        public float x, y, z;
        public Vector3(float x, float y, float z) { this.x = x; this.y = y; this.z = z; }
    }
    public struct Vector4
    {
        public float x, y, z, w;
        public Vector4(float x, float y, float z, float w) { this.x = x; this.y = y; this.z = z; this.w = w; }
    }
    public struct Matrix44
    {
        public Vector4 right, up, at, pos;
    }
}

internal static class DriveSlopeVisualHarness
{
    private static int checks;
    private static void Check(bool value, string message)
    { checks++; if (!value) throw new Exception(message); }
    private static void Near(float actual, float expected, float tolerance, string message)
    { Check(Math.Abs(actual - expected) <= tolerance, message + " actual=" + actual + " expected=" + expected); }
    private static float Length(Vector4 v)
    { return (float)Math.Sqrt(v.x * v.x + v.y * v.y + v.z * v.z); }
    private static float Dot(Vector4 a, Vector4 b)
    { return a.x * b.x + a.y * b.y + a.z * b.z; }
    private static float Determinant(Matrix44 m)
    {
        return (m.right.y * m.up.z - m.right.z * m.up.y) * m.at.x +
            (m.right.z * m.up.x - m.right.x * m.up.z) * m.at.y +
            (m.right.x * m.up.y - m.right.y * m.up.x) * m.at.z;
    }
    private static Matrix44 Identity(float right = 1f, float up = 1f, float at = 1f)
    {
        return new Matrix44 {
            right = new Vector4(right, 0, 0, 0), up = new Vector4(0, up, 0, 0),
            at = new Vector4(0, 0, at, 0), pos = new Vector4(5, 6, 7, 1) };
    }
    private static bool Build(Matrix44 original, Vector3 heading, float forward, float side,
        out Matrix44 result, out float dot)
    {
        float fl = 10 + 1.45f * forward + 0.8f * side;
        float fr = 10 + 1.45f * forward - 0.8f * side;
        float rl = 10 - 1.45f * forward + 0.8f * side;
        float rr = 10 - 1.45f * forward - 0.8f * side;
        float fg, sg;
        bool built = DriveSlopeVisual.TryBuild(original, new Vector3(11, 10, 12), heading,
            fl, fr, rl, rr, out result, out fg, out sg, out dot);
        Near(fg, forward, 0.00001f, "forward gradient");
        Near(sg, side, 0.00001f, "side gradient");
        return built;
    }
    private static void Orthonormal(Matrix44 m, float r, float u, float a, float sign)
    {
        Near(Length(m.right), r, 0.0001f, "right scale");
        Near(Length(m.up), u, 0.0001f, "up scale");
        Near(Length(m.at), a, 0.0001f, "at scale");
        Near(Dot(m.right, m.up), 0, 0.0001f, "right/up orthogonal");
        Near(Dot(m.right, m.at), 0, 0.0001f, "right/at orthogonal");
        Near(Dot(m.up, m.at), 0, 0.0001f, "up/at orthogonal");
        Check(Math.Sign(Determinant(m)) == Math.Sign(sign), "handedness preserved");
        Near(m.pos.x, 11, 0.00001f, "position x");
        Near(m.pos.y, 10, 0.00001f, "position y");
        Near(m.pos.z, 12, 0.00001f, "position z");
        Near(m.pos.w, 1, 0.00001f, "position w");
    }
    public static void Main()
    {
        Matrix44 value; float dot;
        Check(!Build(Identity(), new Vector3(0, 0, 1), 0, 0, out value, out dot), "flat remains native");
        Check(Build(Identity(2, 3, 4), new Vector3(0, 0, 1), 0.2f, 0, out value, out dot), "uphill built");
        Check(value.at.y > 0 && value.up.z < 0 && dot > 0.99f, "nose rises uphill");
        Orthonormal(value, 2, 3, 4, 1);
        Check(Build(Identity(), new Vector3(0, 0, 1), -0.2f, 0, out value, out dot), "downhill built");
        Check(value.at.y < 0 && value.up.z > 0, "nose descends downhill");
        Check(Build(Identity(), new Vector3(0, 0, 1), 0, 0.15f, out value, out dot), "side grade built");
        Check(value.right.y > 0, "higher right side raises right axis");
        Orthonormal(value, 1, 1, 1, 1);
        Matrix44 yaw = Identity();
        yaw.right = new Vector4(0, 0, -1, 0); yaw.at = new Vector4(1, 0, 0, 0);
        Check(Build(yaw, new Vector3(1, 0, 0), 0.2f, 0, out value, out dot), "yaw +X built");
        Check(value.at.x > 0 && value.at.y > 0 && value.right.z < 0, "yaw and uphill sign");
        Orthonormal(value, 1, 1, 1, 1);
        Matrix44 mirrored = Identity(); mirrored.right.x = -1;
        Check(Build(mirrored, new Vector3(0, 0, 1), 0.1f, 0, out value, out dot), "mirror built");
        Check(value.at.z > 0 && value.up.y > 0, "mirrored nose and up remain stable");
        Orthonormal(value, 1, 1, 1, -1);
        Matrix44 fixedBasis = Identity(2, 3, 4);
        Check(Build(fixedBasis, new Vector3(1, 0, 0), 0.1f, 0, out value, out dot), "90-degree turn built");
        Check(value.at.x > 3.9f && value.right.z < -1.9f && dot == 1f, "90-degree nose remains At");
        Orthonormal(value, 2, 3, 4, 1);
        Check(Build(fixedBasis, new Vector3(0, 0, -1), 0.1f, 0, out value, out dot), "180-degree turn built");
        Check(value.at.z < -3.9f && value.right.x < -1.9f && dot == 1f, "180-degree nose remains At");
        Orthonormal(value, 2, 3, 4, 1);
        Check(!Build(Identity(), new Vector3(0, 0, 1), 0.7f, 0, out value, out dot), "unsafe grade rejected");
        Check(DriveSlopeVisual.NeedsFlatReset(Identity()) == false, "flat requires no reset");
        Check(Build(Identity(), new Vector3(0, 0, 1), 0.1f, 0, out value, out dot) &&
            DriveSlopeVisual.NeedsFlatReset(value), "sloped matrix resets on flat");
        Console.WriteLine("Drive slope visual: " + checks + " checks passed");
    }
}
