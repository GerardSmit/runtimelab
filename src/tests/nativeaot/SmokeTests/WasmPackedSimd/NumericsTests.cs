// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

// Tests the System.Numerics vector types that are SIMD types (Vector2, Vector3, Vector4, Plane, Quaternion, and
// Matrix4x4, which is made of Vector4 rows) against scalar references, plus the ways such values are passed around.
public static unsafe partial class Program
{
    private static void TestNumerics()
    {
        Section("Vector2");
        TestVector2();
        Section("Vector3");
        TestVector3();
        Section("Vector4");
        TestVector4();
        Section("Quaternion");
        TestQuaternion();
        Section("Plane");
        TestPlane();
        Section("Matrix4x4");
        TestMatrix4x4Operations();
        Section("NumericsValues");
        TestNumericsValues();
    }

    // Finite inputs: the reference computations below reorder additions, which is only checked approximately.
    private static readonly float[] s_numericsPool = [0f, -0f, 1f, -1f, 0.5f, -2.5f, 3.75f, -7.25f, 100.1f, 0.1f, 42f, -13.5f, 2f, 1e-3f];

    private static Vector4[] Vector4Inputs()
    {
        var result = new Vector4[SeedCount + 2];
        for (int i = 0; i < SeedCount; i++)
        {
            float[] p = s_numericsPool;
            result[i] = new Vector4(p[i % p.Length], p[(i * 5 + 1) % p.Length], p[(i * 3 + 2) % p.Length], p[(i * 7 + 3) % p.Length]);
        }
        result[SeedCount] = new Vector4(float.NaN, float.PositiveInfinity, float.NegativeInfinity, float.Epsilon);
        result[SeedCount + 1] = new Vector4(float.MaxValue, float.MinValue, -float.Epsilon, 16777217f);
        return result;
    }

    private static bool Close(float actual, float expected)
    {
        if (actual.Equals(expected))
        {
            return true;
        }
        float scale = MathF.Max(1f, MathF.Max(MathF.Abs(actual), MathF.Abs(expected)));
        return MathF.Abs(actual - expected) <= 1e-4f * scale;
    }

    private static void CheckF(string name, float actual, float expected, bool exact = true)
    {
        bool ok = exact ? actual.Equals(expected) : Close(actual, expected);
        Check($"{name}: {actual} != {expected}", ok);
    }

    private static void CheckV4(string name, Vector4 actual, float x, float y, float z, float w, bool exact = true)
    {
        CheckF(name + ".X", actual.X, x, exact);
        CheckF(name + ".Y", actual.Y, y, exact);
        CheckF(name + ".Z", actual.Z, z, exact);
        CheckF(name + ".W", actual.W, w, exact);
    }

    private static void CheckV4(string name, Vector4 actual, Func<int, float> expected, bool exact = true) =>
        CheckV4(name, actual, expected(0), expected(1), expected(2), expected(3), exact);

    private static float E(Vector4 v, int i) => i switch { 0 => v.X, 1 => v.Y, 2 => v.Z, _ => v.W };

    private static void CheckQ(string name, Quaternion actual, float x, float y, float z, float w, bool exact = true)
    {
        CheckF(name + ".X", actual.X, x, exact);
        CheckF(name + ".Y", actual.Y, y, exact);
        CheckF(name + ".Z", actual.Z, z, exact);
        CheckF(name + ".W", actual.W, w, exact);
    }

    private static void CheckM(string name, Matrix4x4 actual, Matrix4x4 expected, bool exact = true)
    {
        for (int r = 0; r < 4; r++)
        {
            for (int c = 0; c < 4; c++)
            {
                CheckF($"{name}[{r},{c}]", actual[r, c], expected[r, c], exact);
            }
        }
    }

    private static void CheckV2(string name, Vector2 actual, float x, float y, bool exact = true)
    {
        CheckF(name + ".X", actual.X, x, exact);
        CheckF(name + ".Y", actual.Y, y, exact);
    }

    private static void CheckV3(string name, Vector3 actual, float x, float y, float z, bool exact = true)
    {
        CheckF(name + ".X", actual.X, x, exact);
        CheckF(name + ".Y", actual.Y, y, exact);
        CheckF(name + ".Z", actual.Z, z, exact);
    }

    // ------------------------------------------------------------------------------------------------------------
    // Vector2 and Vector3 (8 and 12 bytes, computed with Vector128<float>)
    // ------------------------------------------------------------------------------------------------------------

    private static void TestVector2()
    {
        Vector4[] inputs = Vector4Inputs();
        foreach (Vector4 i4 in inputs)
        {
            foreach (Vector4 j4 in inputs)
            {
                Vector2 a = Opaque(new Vector2(i4.X, i4.Y)), b = Opaque(new Vector2(j4.Z, j4.W));
                string s = $"({a}, {b})";
                CheckV2("Add" + s, a + b, a.X + b.X, a.Y + b.Y);
                CheckV2("Subtract" + s, a - b, a.X - b.X, a.Y - b.Y);
                CheckV2("Multiply" + s, a * b, a.X * b.X, a.Y * b.Y);
                CheckV2("Divide" + s, a / b, a.X / b.X, a.Y / b.Y);
                CheckV2("MultiplyScalar" + s, a * b.X, a.X * b.X, a.Y * b.X);
                CheckV2("Min" + s, Vector2.Min(a, b), RMinF(a.X, b.X), RMinF(a.Y, b.Y));
                CheckV2("Max" + s, Vector2.Max(a, b), RMaxF(a.X, b.X), RMaxF(a.Y, b.Y));
                Check("Equality" + s, (a == b) == (a.X == b.X && a.Y == b.Y));
                Check("Inequality" + s, (a != b) == !(a.X == b.X && a.Y == b.Y));
                Check("Equals" + s, a.Equals(b) == (a.X.Equals(b.X) && a.Y.Equals(b.Y)));
                if (float.IsFinite(a.X + a.Y + b.X + b.Y))
                {
                    CheckF("Dot" + s, Vector2.Dot(a, b), a.X * b.X + a.Y * b.Y, exact: false);
                    float dx = a.X - b.X, dy = a.Y - b.Y;
                    CheckF("Distance" + s, Vector2.Distance(a, b), MathF.Sqrt(dx * dx + dy * dy), exact: false);
                    CheckF("Cross" + s, Vector2.Cross(a, b), a.X * b.Y - a.Y * b.X, exact: false);
                }
            }

            Vector2 v = Opaque(new Vector2(i4.Z, i4.X));
            string n = $"({v})";
            CheckV2("Negate" + n, -v, -v.X, -v.Y);
            CheckV2("Abs" + n, Vector2.Abs(v), MathF.Abs(v.X), MathF.Abs(v.Y));
            CheckV2("SquareRoot" + n, Vector2.SquareRoot(v), MathF.Sqrt(v.X), MathF.Sqrt(v.Y));
            CheckV2("Clamp" + n, Vector2.Clamp(v, new Vector2(-1f), new Vector2(2f)), RMinF(RMaxF(v.X, -1f), 2f), RMinF(RMaxF(v.Y, -1f), 2f));
            float lsq = v.X * v.X + v.Y * v.Y;
            if (float.IsFinite(lsq))
            {
                CheckF("Length" + n, v.Length(), MathF.Sqrt(lsq), exact: false);
                if (lsq > 1e-3f)
                {
                    CheckV2("Normalize" + n, Vector2.Normalize(v), v.X / MathF.Sqrt(lsq), v.Y / MathF.Sqrt(lsq), exact: false);
                }
            }
            if (float.IsFinite(v.X + v.Y))
            {
                CheckV2("Transform" + n, Vector2.Transform(v, Matrix3x2.CreateTranslation(1f, 2f)), v.X + 1f, v.Y + 2f, exact: false);
                CheckV2("TransformNormal" + n, Vector2.TransformNormal(v, Matrix3x2.CreateScale(2f)), v.X * 2f, v.Y * 2f, exact: false);
            }

            Vector128<float> widened = v.AsVector128();
            Check("AsVector128" + n, widened.GetElement(0).Equals(v.X) && widened.GetElement(1).Equals(v.Y) && widened.GetElement(2) == 0f && widened.GetElement(3) == 0f);
            CheckV2("AsVector128Unsafe" + n, v.AsVector128Unsafe().AsVector2(), v.X, v.Y);
            CheckV2("AsVector2" + n, Vector128.Create(v.X, v.Y, 7f, 8f).AsVector2(), v.X, v.Y);
            CheckV2("Create" + n, Vector2.Create(Opaque(v.X), Opaque(v.Y)), v.X, v.Y);
            CheckF("Indexer" + n, v[Opaque(1)], v.Y);
            Check("GetHashCode" + n, v.GetHashCode() == new Vector2(v.X, v.Y).GetHashCode());
        }

        CheckV2("Constant", new Vector2(1f, 2f) * 3f + Vector2.UnitY, 3f, 7f);
        CheckV2("Zero", Opaque(Vector2.Zero), 0f, 0f);
        Check("ConstantAsVector128", new Vector2(1f, 2f).AsVector128() == Vector128.Create(1f, 2f, 0f, 0f));
    }

    private static void TestVector3()
    {
        Vector4[] inputs = Vector4Inputs();
        foreach (Vector4 i4 in inputs)
        {
            foreach (Vector4 j4 in inputs)
            {
                Vector3 a = Opaque(new Vector3(i4.X, i4.Y, i4.Z)), b = Opaque(new Vector3(j4.W, j4.Z, j4.X));
                string s = $"({a}, {b})";
                CheckV3("Add" + s, a + b, a.X + b.X, a.Y + b.Y, a.Z + b.Z);
                CheckV3("Subtract" + s, a - b, a.X - b.X, a.Y - b.Y, a.Z - b.Z);
                CheckV3("Multiply" + s, a * b, a.X * b.X, a.Y * b.Y, a.Z * b.Z);
                CheckV3("Divide" + s, a / b, a.X / b.X, a.Y / b.Y, a.Z / b.Z);
                CheckV3("DivideScalar" + s, a / b.Y, a.X / b.Y, a.Y / b.Y, a.Z / b.Y);
                CheckV3("Min" + s, Vector3.Min(a, b), RMinF(a.X, b.X), RMinF(a.Y, b.Y), RMinF(a.Z, b.Z));
                CheckV3("Max" + s, Vector3.Max(a, b), RMaxF(a.X, b.X), RMaxF(a.Y, b.Y), RMaxF(a.Z, b.Z));
                Check("Equality" + s, (a == b) == (a.X == b.X && a.Y == b.Y && a.Z == b.Z));
                Check("Equals" + s, a.Equals(b) == (a.X.Equals(b.X) && a.Y.Equals(b.Y) && a.Z.Equals(b.Z)));
                if (float.IsFinite(a.X + a.Y + a.Z + b.X + b.Y + b.Z))
                {
                    CheckF("Dot" + s, Vector3.Dot(a, b), a.X * b.X + a.Y * b.Y + a.Z * b.Z, exact: false);
                    CheckV3("Cross" + s, Vector3.Cross(a, b), a.Y * b.Z - a.Z * b.Y, a.Z * b.X - a.X * b.Z, a.X * b.Y - a.Y * b.X, exact: false);
                    float dx = a.X - b.X, dy = a.Y - b.Y, dz = a.Z - b.Z;
                    CheckF("DistanceSquared" + s, Vector3.DistanceSquared(a, b), dx * dx + dy * dy + dz * dz, exact: false);
                    CheckV3("Lerp" + s, Vector3.Lerp(a, b, 0.75f), a.X * 0.25f + b.X * 0.75f, a.Y * 0.25f + b.Y * 0.75f, a.Z * 0.25f + b.Z * 0.75f, exact: false);
                }
            }

            Vector3 v = Opaque(new Vector3(i4.W, i4.Y, i4.X));
            string n = $"({v})";
            CheckV3("Negate" + n, -v, -v.X, -v.Y, -v.Z);
            CheckV3("Abs" + n, Vector3.Abs(v), MathF.Abs(v.X), MathF.Abs(v.Y), MathF.Abs(v.Z));
            CheckV3("SquareRoot" + n, Vector3.SquareRoot(v), MathF.Sqrt(v.X), MathF.Sqrt(v.Y), MathF.Sqrt(v.Z));
            float lsq = v.X * v.X + v.Y * v.Y + v.Z * v.Z;
            if (float.IsFinite(lsq))
            {
                CheckF("LengthSquared" + n, v.LengthSquared(), lsq, exact: false);
                if (lsq > 1e-3f)
                {
                    float len = MathF.Sqrt(lsq);
                    CheckV3("Normalize" + n, Vector3.Normalize(v), v.X / len, v.Y / len, v.Z / len, exact: false);
                }
                CheckV3("Transform" + n, Vector3.Transform(v, Matrix4x4.CreateTranslation(1f, 2f, 3f)), v.X + 1f, v.Y + 2f, v.Z + 3f, exact: false);
                CheckV3("TransformNormal" + n, Vector3.TransformNormal(v, Matrix4x4.CreateTranslation(1f, 2f, 3f)), v.X, v.Y, v.Z, exact: false);
                CheckV3("Reflect" + n, Vector3.Reflect(v, Vector3.UnitY), v.X, -v.Y, v.Z, exact: false);
            }

            Vector128<float> widened = v.AsVector128();
            Check("AsVector128" + n, widened.GetElement(2).Equals(v.Z) && widened.GetElement(3) == 0f);
            CheckV3("AsVector128Unsafe" + n, v.AsVector128Unsafe().AsVector3(), v.X, v.Y, v.Z);
            CheckV3("AsVector3" + n, Vector128.Create(v.X, v.Y, v.Z, 8f).AsVector3(), v.X, v.Y, v.Z);
            CheckV3("FromVector2" + n, new Vector3(new Vector2(v.X, v.Y), v.Z), v.X, v.Y, v.Z);
            Vector4 asVector4 = new Vector4(v, 5f);
            CheckV4("Vector4FromVector3" + n, asVector4, v.X, v.Y, v.Z, 5f);
            CheckV3("Vector4AsVector3" + n, asVector4.AsVector3(), v.X, v.Y, v.Z);
            CheckF("Indexer" + n, v[Opaque(2)], v.Z);
            float[] array = new float[5];
            array[4] = 9f;
            v.CopyTo(array, 1);
            Check("CopyTo" + n, array[0] == 0f && array[1].Equals(v.X) && array[3].Equals(v.Z) && array[4] == 9f);
        }

        CheckV3("Constant", new Vector3(1f, 2f, 3f) * 2f - Vector3.One, 1f, 3f, 5f);
        CheckF("ConstantLength", new Vector3(2f, 3f, 6f).Length(), 7f);
        Check("ToString", Opaque(new Vector3(1f, 2f, 3f)).ToString().StartsWith("<1"));
    }

    // ------------------------------------------------------------------------------------------------------------
    // Vector4
    // ------------------------------------------------------------------------------------------------------------

    private static void TestVector4()
    {
        Vector4[] inputs = Vector4Inputs();
        foreach (Vector4 a in inputs)
        {
            foreach (Vector4 b in inputs)
            {
                Vector4 oa = Opaque(a), ob = Opaque(b);
                string s = $"({a}, {b})";
                float k = Opaque(b.Y);

                CheckV4("Add" + s, oa + ob, i => E(a, i) + E(b, i));
                CheckV4("Subtract" + s, oa - ob, i => E(a, i) - E(b, i));
                CheckV4("Multiply" + s, oa * ob, i => E(a, i) * E(b, i));
                CheckV4("Divide" + s, oa / ob, i => E(a, i) / E(b, i));
                CheckV4("MultiplyScalar" + s, oa * k, i => E(a, i) * k);
                CheckV4("ScalarMultiply" + s, k * oa, i => k * E(a, i));
                CheckV4("DivideScalar" + s, oa / k, i => E(a, i) / k);
                CheckV4("Min" + s, Vector4.Min(oa, ob), i => RMinF(E(a, i), E(b, i)));
                CheckV4("Max" + s, Vector4.Max(oa, ob), i => RMaxF(E(a, i), E(b, i)));
                CheckV4("Lerp" + s, Vector4.Lerp(oa, ob, 0.25f), i => E(a, i) * 0.75f + E(b, i) * 0.25f, exact: false);
                CheckV4("FusedMultiplyAdd" + s, Vector4.FusedMultiplyAdd(oa, ob, oa), i => MathF.FusedMultiplyAdd(E(a, i), E(b, i), E(a, i)));
                Check("Equality" + s, (oa == ob) == (a.X == b.X && a.Y == b.Y && a.Z == b.Z && a.W == b.W));
                Check("Inequality" + s, (oa != ob) == !(a.X == b.X && a.Y == b.Y && a.Z == b.Z && a.W == b.W));
                Check("Equals" + s, oa.Equals(ob) == (a.X.Equals(b.X) && a.Y.Equals(b.Y) && a.Z.Equals(b.Z) && a.W.Equals(b.W)));

                if (float.IsFinite(a.X + a.Y + a.Z + a.W + b.X + b.Y + b.Z + b.W))
                {
                    CheckF("Dot" + s, Vector4.Dot(oa, ob), a.X * b.X + a.Y * b.Y + a.Z * b.Z + a.W * b.W, exact: false);
                    float dx = a.X - b.X, dy = a.Y - b.Y, dz = a.Z - b.Z, dw = a.W - b.W;
                    CheckF("DistanceSquared" + s, Vector4.DistanceSquared(oa, ob), dx * dx + dy * dy + dz * dz + dw * dw, exact: false);
                    CheckF("Distance" + s, Vector4.Distance(oa, ob), MathF.Sqrt(dx * dx + dy * dy + dz * dz + dw * dw), exact: false);
                }
            }

            Vector4 o = Opaque(a);
            string n = $"({a})";
            CheckV4("Negate" + n, -o, i => -E(a, i));
            CheckV4("Abs" + n, Vector4.Abs(o), i => MathF.Abs(E(a, i)));
            CheckV4("SquareRoot" + n, Vector4.SquareRoot(o), i => MathF.Sqrt(E(a, i)));
            CheckV4("Clamp" + n, Vector4.Clamp(o, new Vector4(-1f), new Vector4(2f)), i => RMinF(RMaxF(E(a, i), -1f), 2f));
            CheckV4("Round" + n, Vector4.Round(o), i => MathF.Round(E(a, i)));
            CheckV4("Truncate" + n, Vector4.Truncate(o), i => MathF.Truncate(E(a, i)));
            CheckV4("Swizzle" + n, new Vector4(o.W, o.Z, o.Y, o.X), a.W, a.Z, a.Y, a.X);
            CheckV4("WithElement" + n, o with { Z = 5f }, a.X, a.Y, 5f, a.W);
            CheckF("Indexer" + n, o[Opaque(2)], a.Z);

            if (float.IsFinite(a.X + a.Y + a.Z + a.W))
            {
                float lsq = a.X * a.X + a.Y * a.Y + a.Z * a.Z + a.W * a.W;
                CheckF("LengthSquared" + n, o.LengthSquared(), lsq, exact: false);
                CheckF("Length" + n, o.Length(), MathF.Sqrt(lsq), exact: false);
                if (lsq > 1e-3f)
                {
                    float len = MathF.Sqrt(lsq);
                    CheckV4("Normalize" + n, Vector4.Normalize(o), i => E(a, i) / len, exact: false);
                }
            }

            // Conversions to and from the other representations of four floats.
            Vector128<float> v128 = o.AsVector128();
            CheckV4("AsVector128" + n, v128.AsVector4(), a.X, a.Y, a.Z, a.W);
            CheckF("AsVector128.GetElement" + n, v128.GetElement(3), a.W);
            CheckV4("Create" + n, Vector4.Create(Opaque(a.X), Opaque(a.Y), Opaque(a.Z), Opaque(a.W)), a.X, a.Y, a.Z, a.W);
            CheckV4("CreateSplat" + n, Vector4.Create(Opaque(a.Y)), a.Y, a.Y, a.Y, a.Y);
            float[] array = new float[5];
            o.CopyTo(array, 1);
            Check("CopyTo" + n, array[0] == 0 && array[1].Equals(a.X) && array[2].Equals(a.Y) && array[3].Equals(a.Z) && array[4].Equals(a.W));
            CheckV4("CreateFromSpan" + n, Vector4.Create(array.AsSpan(1)), a.X, a.Y, a.Z, a.W);
            Vector4 roundTrip = Unsafe.ReadUnaligned<Vector4>(ref Unsafe.As<float, byte>(ref array[1]));
            CheckV4("ReadUnaligned" + n, roundTrip, a.X, a.Y, a.Z, a.W);
            Check("GetHashCode" + n, o.GetHashCode() == new Vector4(a.X, a.Y, a.Z, a.W).GetHashCode());
        }

        CheckV4("Zero", Opaque(Vector4.Zero), 0f, 0f, 0f, 0f);
        CheckV4("One", Opaque(Vector4.One), 1f, 1f, 1f, 1f);
        CheckV4("UnitZ", Opaque(Vector4.UnitZ), 0f, 0f, 1f, 0f);
        CheckV4("Constant", new Vector4(1f, 2f, 3f, 4f) * 2f + Vector4.One, 3f, 5f, 7f, 9f);
        CheckF("ConstantDot", Vector4.Dot(new Vector4(1f, 2f, 3f, 4f), new Vector4(5f, 6f, 7f, 8f)), 70f);
        string separator = System.Globalization.NumberFormatInfo.CurrentInfo.NumberGroupSeparator;
        Check("ToString", Opaque(new Vector4(1f, 2f, 3f, 4f)).ToString() == $"<1{separator} 2{separator} 3{separator} 4>");
    }

    private static float RMinF(float a, float b) => float.IsNaN(a) ? a : float.IsNaN(b) ? b : MathF.Min(a, b);
    private static float RMaxF(float a, float b) => float.IsNaN(a) ? a : float.IsNaN(b) ? b : MathF.Max(a, b);

    // ------------------------------------------------------------------------------------------------------------
    // Quaternion
    // ------------------------------------------------------------------------------------------------------------

    private static void TestQuaternion()
    {
        Vector4[] inputs = Vector4Inputs();
        for (int ia = 0; ia < SeedCount; ia++)
        {
            for (int ib = 0; ib < SeedCount; ib++)
            {
                Vector4 a = inputs[ia], b = inputs[ib];
                Quaternion qa = Opaque(new Quaternion(a.X, a.Y, a.Z, a.W)), qb = Opaque(new Quaternion(b.X, b.Y, b.Z, b.W));
                string s = $"({a}, {b})";

                // Hamilton product.
                float x = a.W * b.X + a.X * b.W + a.Y * b.Z - a.Z * b.Y;
                float y = a.W * b.Y - a.X * b.Z + a.Y * b.W + a.Z * b.X;
                float z = a.W * b.Z + a.X * b.Y - a.Y * b.X + a.Z * b.W;
                float w = a.W * b.W - a.X * b.X - a.Y * b.Y - a.Z * b.Z;
                CheckQ("Multiply" + s, qa * qb, x, y, z, w, exact: false);
                CheckQ("Concatenate" + s, Quaternion.Concatenate(qb, qa), x, y, z, w, exact: false);
                CheckQ("Add" + s, qa + qb, a.X + b.X, a.Y + b.Y, a.Z + b.Z, a.W + b.W);
                CheckQ("Subtract" + s, qa - qb, a.X - b.X, a.Y - b.Y, a.Z - b.Z, a.W - b.W);
                CheckF("Dot" + s, Quaternion.Dot(qa, qb), a.X * b.X + a.Y * b.Y + a.Z * b.Z + a.W * b.W, exact: false);
                Check("Equality" + s, (qa == qb) == (a.X == b.X && a.Y == b.Y && a.Z == b.Z && a.W == b.W));
                Quaternion na = Quaternion.Normalize(qa + Quaternion.Identity), nb = Quaternion.Normalize(qb + Quaternion.Identity);
                if (float.IsFinite(na.W) && float.IsFinite(nb.W))
                {
                    CheckF("Lerp.Length" + s, Quaternion.Lerp(na, nb, 0.25f).Length(), 1f, exact: false);
                }
            }

            Vector4 v = inputs[ia];
            Quaternion q = Opaque(new Quaternion(v.X, v.Y, v.Z, v.W));
            string n = $"({v})";
            CheckQ("Conjugate" + n, Quaternion.Conjugate(q), -v.X, -v.Y, -v.Z, v.W);
            CheckQ("Negate" + n, -q, -v.X, -v.Y, -v.Z, -v.W);
            float lsq = v.X * v.X + v.Y * v.Y + v.Z * v.Z + v.W * v.W;
            CheckF("LengthSquared" + n, q.LengthSquared(), lsq, exact: false);
            if (lsq > 1e-3f)
            {
                float len = MathF.Sqrt(lsq);
                CheckQ("Normalize" + n, Quaternion.Normalize(q), v.X / len, v.Y / len, v.Z / len, v.W / len, exact: false);
                CheckQ("Inverse" + n, Quaternion.Inverse(q), -v.X / lsq, -v.Y / lsq, -v.Z / lsq, v.W / lsq, exact: false);
                Quaternion product = q * Quaternion.Inverse(q);
                CheckQ("InverseProduct" + n, product, 0f, 0f, 0f, 1f, exact: false);
            }
        }

        // Rotations: compare against the rotation matrix built from the scalar formulas.
        foreach (float angle in new[] { 0f, 0.5f, 1f, -2f, 3.1f })
        {
            Quaternion q = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, Opaque(angle));
            CheckQ($"CreateFromAxisAngle({angle})", q, 0f, 0f, MathF.Sin(angle / 2), MathF.Cos(angle / 2), exact: false);
            Vector4 rotated = Vector4.Transform(new Vector4(1f, 0f, 0f, 1f), q);
            CheckV4($"TransformByQuaternion({angle})", rotated, MathF.Cos(angle), MathF.Sin(angle), 0f, 1f, exact: false);
            CheckM($"CreateFromQuaternion({angle})", Matrix4x4.CreateFromQuaternion(q), Matrix4x4.CreateRotationZ(angle), exact: false);
            Quaternion ypr = Quaternion.CreateFromYawPitchRoll(Opaque(angle), 0f, 0f);
            CheckQ($"CreateFromYawPitchRoll({angle})", ypr, 0f, MathF.Sin(angle / 2), 0f, MathF.Cos(angle / 2), exact: false);
            Quaternion half = Quaternion.Slerp(Quaternion.Identity, q, 0.5f);
            CheckQ($"Slerp({angle})", half, 0f, 0f, MathF.Sin(angle / 4), MathF.Cos(angle / 4), exact: false);
        }
    }

    // ------------------------------------------------------------------------------------------------------------
    // Plane
    // ------------------------------------------------------------------------------------------------------------

    private static void TestPlane()
    {
        Vector4[] inputs = Vector4Inputs();
        for (int i = 0; i < SeedCount; i++)
        {
            Vector4 v = inputs[i], u = inputs[(i + 3) % SeedCount];
            Plane p = Opaque(new Plane(v.X, v.Y, v.Z, v.W));
            string n = $"({v}, {u})";
            CheckF("Normal.X" + n, p.Normal.X, v.X);
            CheckF("D" + n, p.D, v.W);
            CheckF("Dot" + n, Plane.Dot(p, Opaque(u)), v.X * u.X + v.Y * u.Y + v.Z * u.Z + v.W * u.W, exact: false);
            CheckF("DotCoordinate" + n, Plane.DotCoordinate(p, new Vector3(u.X, u.Y, u.Z)), v.X * u.X + v.Y * u.Y + v.Z * u.Z + v.W, exact: false);
            CheckF("DotNormal" + n, Plane.DotNormal(p, new Vector3(u.X, u.Y, u.Z)), v.X * u.X + v.Y * u.Y + v.Z * u.Z, exact: false);
            float nl = MathF.Sqrt(v.X * v.X + v.Y * v.Y + v.Z * v.Z);
            if (nl > 1e-3f)
            {
                Plane normalized = Plane.Normalize(p);
                CheckF("Normalize.X" + n, normalized.Normal.X, v.X / nl, exact: false);
                CheckF("Normalize.D" + n, normalized.D, v.W / nl, exact: false);
            }
            Check("Equality" + n, (p == new Plane(v)) && (p != new Plane(u)) == (v != u));
            Plane translated = Plane.Transform(p, Matrix4x4.Identity);
            CheckF("TransformIdentity.D" + n, translated.D, v.W, exact: false);
            Plane rotated = Plane.Transform(p, Quaternion.Identity);
            CheckF("TransformQuaternion.Normal.Y" + n, rotated.Normal.Y, v.Y, exact: false);
        }

        Plane fromVertices = Plane.CreateFromVertices(new Vector3(0f, 0f, 1f), new Vector3(1f, 0f, 1f), new Vector3(0f, 1f, 1f));
        CheckF("CreateFromVertices.Normal.Z", fromVertices.Normal.Z, 1f, exact: false);
        CheckF("CreateFromVertices.D", fromVertices.D, -1f, exact: false);
    }

    // ------------------------------------------------------------------------------------------------------------
    // Matrix4x4
    // ------------------------------------------------------------------------------------------------------------

    private static Matrix4x4 RMultiply(Matrix4x4 a, Matrix4x4 b)
    {
        Matrix4x4 r = default;
        for (int i = 0; i < 4; i++)
        {
            for (int j = 0; j < 4; j++)
            {
                float sum = 0;
                for (int k = 0; k < 4; k++)
                {
                    sum += a[i, k] * b[k, j];
                }
                r[i, j] = sum;
            }
        }
        return r;
    }

    private static Matrix4x4 MatrixFrom(Vector4[] inputs, int seed)
    {
        Vector4 r0 = inputs[seed % SeedCount], r1 = inputs[(seed + 1) % SeedCount], r2 = inputs[(seed + 2) % SeedCount], r3 = inputs[(seed + 5) % SeedCount];
        return new Matrix4x4(r0.X, r0.Y, r0.Z, r0.W, r1.X, r1.Y, r1.Z, r1.W, r2.X, r2.Y, r2.Z, r2.W, r3.X, r3.Y, r3.Z, r3.W);
    }

    private static void TestMatrix4x4Operations()
    {
        Vector4[] inputs = Vector4Inputs();
        for (int i = 0; i < SeedCount; i++)
        {
            Matrix4x4 a = Opaque(MatrixFrom(inputs, i)), b = Opaque(MatrixFrom(inputs, i + 7));
            string n = $"({i})";
            CheckM("Multiply" + n, a * b, RMultiply(a, b), exact: false);
            Matrix4x4 sum = default, transpose = default;
            for (int r = 0; r < 4; r++)
            {
                for (int c = 0; c < 4; c++)
                {
                    sum[r, c] = a[r, c] + b[r, c];
                    transpose[r, c] = a[c, r];
                }
            }
            CheckM("Add" + n, a + b, sum);
            CheckM("Transpose" + n, Matrix4x4.Transpose(a), transpose);
            CheckM("Negate" + n, -(-a), a);
            Check("Equality" + n, (a == Opaque(MatrixFrom(inputs, i))) && ((a != b) == !RMatrixEquals(a, b)));

            Vector4 v = inputs[(i + 4) % SeedCount];
            float[] t = new float[4];
            for (int c = 0; c < 4; c++)
            {
                t[c] = v.X * a[0, c] + v.Y * a[1, c] + v.Z * a[2, c] + v.W * a[3, c];
            }
            CheckV4("Transform" + n, Vector4.Transform(Opaque(v), a), t[0], t[1], t[2], t[3], exact: false);

            // Diagonally dominant, so that the inverse is well-conditioned.
            Matrix4x4 invertible = a * 0.01f + Matrix4x4.Identity * 8f;
            Check("Invert" + n, Matrix4x4.Invert(invertible, out Matrix4x4 inverse));
            CheckM("Invert" + n, RMultiply(invertible, inverse), Matrix4x4.Identity, exact: false);
        }

        Matrix4x4 composed = Matrix4x4.CreateScale(2f, 3f, 4f) * Matrix4x4.CreateRotationY(Opaque(0.7f)) * Matrix4x4.CreateTranslation(1f, -2f, 5f);
        Check("Decompose", Matrix4x4.Decompose(composed, out Vector3 scale, out Quaternion rotation, out Vector3 translation));
        CheckF("Decompose.Scale.Y", scale.Y, 3f, exact: false);
        CheckF("Decompose.Translation.Z", translation.Z, 5f, exact: false);
        CheckQ("Decompose.Rotation", rotation, 0f, MathF.Sin(0.35f), 0f, MathF.Cos(0.35f), exact: false);
        CheckM("Lerp", Matrix4x4.Lerp(Matrix4x4.Identity, Opaque(composed), 1f), composed, exact: false);
    }

    private static bool RMatrixEquals(Matrix4x4 a, Matrix4x4 b)
    {
        for (int r = 0; r < 4; r++)
        {
            for (int c = 0; c < 4; c++)
            {
                if (a[r, c] != b[r, c])
                {
                    return false;
                }
            }
        }
        return true;
    }

    // ------------------------------------------------------------------------------------------------------------
    // Passing SIMD values around: fields, arrays, boxing, generics, by-ref and multiple return values
    // ------------------------------------------------------------------------------------------------------------

    private struct Particle
    {
        public int Id;
        public Vector4 Position;
        public Quaternion Orientation;
        public byte Flag;
        public Plane Bound;
    }

    // Vector3 is 12 bytes: the field after it must survive stores of the vector.
    private struct Vertex
    {
        public Vector3 Position;
        public float Sentinel;
        public Vector2 Uv;
        public short Tail;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Vector3 PassSmall(Vector2 a, Vector3 b, float c, Vector2 d) => new Vector3(a + d, c) + b;

    private sealed class Holder
    {
        public Vector4 Value;
        public static Vector4 s_static = new Vector4(9f, 8f, 7f, 6f);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Vector4 PassMany(Vector4 a, int i, Quaternion q, Vector4 b, Plane p, double d) =>
        a + b * i + new Vector4(q.X, q.Y, q.Z, q.W) + p.Normal.X * Vector4.One + new Vector4((float)d);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Scale(ref Vector4 value, in Vector4 by, out Quaternion asQuaternion)
    {
        value *= by;
        asQuaternion = new Quaternion(value.X, value.Y, value.Z, value.W);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (Vector4, Quaternion) Pair(Vector4 v) => (v + Vector4.One, new Quaternion(v.W, v.Z, v.Y, v.X));

    private static T Identity<T>(T value) => Opaque(value);

    private static void TestNumericsValues()
    {
        Vector4 a = Opaque(new Vector4(1f, 2f, 3f, 4f));
        Vector4 b = Opaque(new Vector4(-1f, 0.5f, 10f, 0f));
        Quaternion q = Opaque(new Quaternion(0.25f, 0.5f, 0.75f, 1f));
        Plane p = Opaque(new Plane(2f, 0f, 0f, 1f));

        CheckV4("PassMany", PassMany(a, 3, q, b, p, 0.5), 1f - 3f + 0.25f + 2f + 0.5f, 2f + 1.5f + 0.5f + 2f + 0.5f, 3f + 30f + 0.75f + 2f + 0.5f, 4f + 0f + 1f + 2f + 0.5f);

        Vector4 scaled = a;
        Scale(ref scaled, in b, out Quaternion asQ);
        CheckV4("ByRef", scaled, -1f, 1f, 30f, 0f);
        CheckQ("Out", asQ, -1f, 1f, 30f, 0f);

        (Vector4 first, Quaternion second) = Pair(a);
        CheckV4("Pair.Item1", first, 2f, 3f, 4f, 5f);
        CheckQ("Pair.Item2", second, 4f, 3f, 2f, 1f);

        var particles = new Particle[3];
        for (int i = 0; i < particles.Length; i++)
        {
            particles[i] = new Particle { Id = i, Position = a * i, Orientation = q, Flag = (byte)i, Bound = p };
        }
        for (int i = 0; i < particles.Length; i++)
        {
            particles[i].Position += b;
        }
        CheckV4("StructArray", particles[2].Position, 1f, 4.5f, 16f, 8f);
        Check("StructArray.Fields", particles[2].Id == 2 && particles[2].Flag == 2 && particles[1].Orientation == q && particles[0].Bound == p);

        var holder = new Holder { Value = a };
        holder.Value = holder.Value * 2f - Holder.s_static;
        CheckV4("ClassField", Opaque(holder).Value, -7f, -4f, -1f, 2f);

        object boxed = Opaque((object)a);
        Check("Boxing", boxed is Vector4 unboxed && unboxed == a);
        Check("BoxedEquals", boxed.Equals(new Vector4(1f, 2f, 3f, 4f)));
        object boxedQ = q;
        Check("BoxingQuaternion", (Quaternion)boxedQ == q);

        CheckV4("Generic", Identity(a), 1f, 2f, 3f, 4f);
        CheckQ("GenericQuaternion", Identity(q), 0.25f, 0.5f, 0.75f, 1f);
        var list = new List<Vector4> { a, b, a + b };
        list.Sort((x, y) => x.Z.CompareTo(y.Z));
        CheckV4("List", list[2], 0f, 2.5f, 13f, 4f);
        var dictionary = new Dictionary<Vector4, int> { [a] = 1, [b] = 2 };
        Check("DictionaryKey", dictionary[Opaque(new Vector4(-1f, 0.5f, 10f, 0f))] == 2);

        CheckV3("PassSmall", PassSmall(new Vector2(1f, 2f), Opaque(new Vector3(10f, 20f, 30f)), 3f, Opaque(new Vector2(0.5f, 0.25f))), 11.5f, 22.25f, 33f);

        var vertices = new Vertex[4];
        for (int i = 0; i < vertices.Length; i++)
        {
            vertices[i] = new Vertex { Sentinel = 100f + i, Tail = (short)(-i) };
        }
        for (int i = 0; i < vertices.Length; i++)
        {
            vertices[i].Position = Opaque(new Vector3(i, i + 1, i + 2)) * 2f;
            vertices[i].Uv = Opaque(new Vector2(i, -i)) + Vector2.One;
        }
        bool verticesOk = true;
        for (int i = 0; i < vertices.Length; i++)
        {
            Vertex vertex = vertices[i];
            verticesOk &= vertex.Position == new Vector3(2 * i, 2 * i + 2, 2 * i + 4) && vertex.Sentinel == 100f + i &&
                          vertex.Uv == new Vector2(i + 1, 1 - i) && vertex.Tail == -i;
        }
        Check("Vector3Fields", verticesOk);

        // Arrays of Vector3 have a 12 byte stride: storing an element must not touch the next one.
        var points = new Vector3[5];
        for (int i = 0; i < points.Length; i++)
        {
            points[i] = new Vector3(i);
        }
        points[2] = Opaque(points[2]) + new Vector3(0.5f);
        points[1] *= Opaque(3f);
        Check("Vector3Array", points[0] == Vector3.Zero && points[1] == new Vector3(3f) && points[2] == new Vector3(2.5f) &&
                              points[3] == new Vector3(3f) && points[4] == new Vector3(4f));
        Check("Vector3ArrayBytes", Unsafe.ByteOffset(ref Unsafe.As<Vector3, byte>(ref points[0]), ref Unsafe.As<Vector3, byte>(ref points[1])) == 12);
        var pairs = new Vector2[3] { new Vector2(1f), new Vector2(2f), new Vector2(3f) };
        pairs[1] = -Opaque(pairs[1]);
        Check("Vector2Array", pairs[0] == new Vector2(1f) && pairs[1] == new Vector2(-2f) && pairs[2] == new Vector2(3f));

        object boxed3 = Opaque((object)new Vector3(1f, 2f, 3f));
        Check("BoxingVector3", boxed3 is Vector3 unboxed3 && unboxed3 == new Vector3(1f, 2f, 3f));
        var set = new HashSet<Vector2> { new Vector2(1f, 2f), new Vector2(1f, 2f), new Vector2(2f, 1f) };
        Check("HashSetVector2", set.Count == 2 && set.Contains(Opaque(new Vector2(2f, 1f))));

        Span<Vector4> span = stackalloc Vector4[4];
        for (int i = 0; i < span.Length; i++)
        {
            span[i] = new Vector4(i);
        }
        Vector4 total = Vector4.Zero;
        foreach (Vector4 v in span)
        {
            total += v;
        }
        CheckV4("Stackalloc", total, 6f, 6f, 6f, 6f);

        Vector4* unaligned = (Vector4*)((byte*)System.Runtime.InteropServices.NativeMemory.Alloc(64) + 4);
        *unaligned = a;
        unaligned[1] = *unaligned * 3f;
        CheckV4("UnalignedPointer", unaligned[1], 3f, 6f, 9f, 12f);
        System.Runtime.InteropServices.NativeMemory.Free((byte*)unaligned - 4);
    }
}
