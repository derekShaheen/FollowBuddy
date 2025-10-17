using System;
using System.Globalization;
using System.Numerics;

namespace FollowBuddy.Pathing
{
    /// <summary>
    /// Integer 2D vector
    /// </summary>
    public struct FBVector2i : IEquatable<FBVector2i>
    {
        public int X;
        public int Y;

        public static FBVector2i Zero { get; } = new FBVector2i(0, 0);
        public static FBVector2i One { get; } = new FBVector2i(1, 1);

        public FBVector2i(int x, int y)
        {
            X = x; Y = y;
        }

        public int Length()
        {
            return (int)Math.Sqrt(LengthSqr());
        }

        public int LengthSqr()
        {
            return X * X + Y * Y;
        }

        public void Normalize()
        {
            int len = Length();
            Divide(ref this, len, out this);
        }

        public FBVector2i Normalized()
        {
            FBVector2i result = this;
            result.Normalize();
            return result;
        }

        public int Distance(FBVector2i v) => Distance(ref this, ref v);
        public float DistanceF(FBVector2i v) => DistanceF(ref this, ref v);
        public int Distance(ref FBVector2i v) => Distance(ref this, ref v);
        public int DistanceSqr(FBVector2i v) => DistanceSqr(ref this, ref v);
        public int DistanceSqr(ref FBVector2i v) => DistanceSqr(ref this, ref v);

        public Vector2 ToVector2() => new Vector2(X, Y);
        public static implicit operator Vector2(FBVector2i vector) => vector.ToVector2();

        public bool Equals(FBVector2i other) => Equals(ref this, ref other);
        public bool Equals(ref FBVector2i other) => Equals(ref this, ref other);
        public static bool Equals(ref FBVector2i v1, ref FBVector2i v2) => (v1.X == v2.X) && (v1.Y == v2.Y);

        public static bool operator ==(FBVector2i ls, FBVector2i rs) => Equals(ref ls, ref rs);
        public static bool operator !=(FBVector2i ls, FBVector2i rs) => !Equals(ref ls, ref rs);

        public override bool Equals(object obj)
        {
            if (obj is null) return false;
            return obj is FBVector2i v && Equals(v);
        }

        public override int GetHashCode() => (X.GetHashCode() * 397) ^ Y.GetHashCode();

        public override string ToString() => string.Format(CultureInfo.InvariantCulture, "{{{0}, {1}}}", X, Y);

        public static FBVector2i operator +(FBVector2i ls, FBVector2i rs) { Add(ref ls, ref rs, out var r); return r; }
        public static FBVector2i operator -(FBVector2i ls, FBVector2i rs) { Subtract(ref ls, ref rs, out var r); return r; }
        public static FBVector2i operator -(FBVector2i v) => new FBVector2i(-v.X, -v.Y);
        public static FBVector2i operator *(FBVector2i ls, FBVector2i rs) { Multiply(ref ls, ref rs, out var r); return r; }
        public static FBVector2i operator *(FBVector2i ls, int rs) { Multiply(ref ls, rs, out var r); return r; }
        public static FBVector2i operator *(FBVector2i ls, float rs) => new FBVector2i((int)(ls.X * rs), (int)(ls.Y * rs));
        public static FBVector2i operator /(FBVector2i ls, FBVector2i rs) { Divide(ref ls, ref rs, out var r); return r; }
        public static FBVector2i operator /(FBVector2i ls, int rs) { Divide(ref ls, rs, out var r); return r; }

        public static void Add(ref FBVector2i v1, ref FBVector2i v2, out FBVector2i result) => result = new FBVector2i(v1.X + v2.X, v1.Y + v2.Y);
        public static void Subtract(ref FBVector2i v1, ref FBVector2i v2, out FBVector2i result) => result = new FBVector2i(v1.X - v2.X, v1.Y - v2.Y);
        public static void Multiply(ref FBVector2i v1, ref FBVector2i v2, out FBVector2i result) => result = new FBVector2i(v1.X * v2.X, v1.Y * v2.Y);
        public static FBVector2i Multiply(FBVector2i v1, FBVector2i v2) => new FBVector2i(v1.X * v2.X, v1.Y * v2.Y);
        public static void Multiply(ref FBVector2i v1, float scalar, out FBVector2i result) => result = new FBVector2i((int)(v1.X * scalar), (int)(v1.Y * scalar));
        public static void Divide(ref FBVector2i v1, ref FBVector2i v2, out FBVector2i result) => result = new FBVector2i(v1.X / v2.X, v1.Y / v2.Y);
        public static void Divide(ref FBVector2i v1, float divisor, out FBVector2i result) => Multiply(ref v1, 1f / divisor, out result);

        public static int Distance(ref FBVector2i v1, ref FBVector2i v2) => (int)Math.Sqrt(DistanceSqr(ref v1, ref v2));
        public static float DistanceF(ref FBVector2i v1, ref FBVector2i v2) => (float)Math.Sqrt(DistanceSqr(ref v1, ref v2));

        public static int DistanceSqr(ref FBVector2i v1, ref FBVector2i v2)
        {
            int dx = v1.X - v2.X;
            int dy = v1.Y - v2.Y;
            return dx * dx + dy * dy;
        }

        public static void GetDirection(ref FBVector2i from, ref FBVector2i to, out FBVector2i dir)
        {
            Subtract(ref to, ref from, out dir);
            dir.Normalize();
        }

        public static FBVector2i Min(FBVector2i v1, FBVector2i v2) { Min(ref v1, ref v2, out var r); return r; }
        public static void Min(ref FBVector2i v1, ref FBVector2i v2, out FBVector2i result) => result = new FBVector2i(Math.Min(v1.X, v2.X), Math.Min(v1.Y, v2.Y));
        public static FBVector2i Max(FBVector2i v1, FBVector2i v2) { Max(ref v1, ref v2, out var r); return r; }
        public static void Max(ref FBVector2i v1, ref FBVector2i v2, out FBVector2i result) => result = new FBVector2i(Math.Max(v1.X, v2.X), Math.Max(v1.Y, v2.Y));
        public static int Dot(FBVector2i v1, FBVector2i v2) => v1.X * v2.X + v1.Y * v2.Y;
    }
}
