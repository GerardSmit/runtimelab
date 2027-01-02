using System;

namespace Game
{
    /// <summary>What a plugin implements.</summary>
    public interface IPlugin
    {
        string Name { get; }
        int Update(int frame);
        void Start(IHost host);
        float Scale(float value);
    }

    /// <summary>What the game gives to a plugin.</summary>
    public interface IHost
    {
        void Log(string message);
        event Action<int> Tick;
    }

    public struct Vector2
    {
        public float X, Y;
        public Vector2(float x, float y) { X = x; Y = y; }
        public float Length() => MathF.Sqrt(X * X + Y * Y);
        public static Vector2 operator +(Vector2 a, Vector2 b) => new Vector2(a.X + b.X, a.Y + b.Y);
    }

    /// <summary>A struct result with references.</summary>
    public struct Labeled
    {
        public string Name;
        public int[] Numbers;
        public override string ToString() => Name + " " + (Numbers[0] + Numbers[1]);
    }

    public interface ILabels
    {
        Labeled Label(int n);
    }

    // For the calls that plugins make into compiled code.
    public enum Hue { Red, Green, Blue }

    public struct Tally
    {
        public string Name;
        public int Count;
        public override string ToString() => Name + ++Count;
        public int Add(int n) => Count += n;
    }

    /// <summary>Its shared code needs "this" boxed.</summary>
    public struct Holder<T>
    {
        public T Value;
        public int Count;
        public string Next() => Value + ":" + ++Count;
    }

    public sealed class Accumulator
    {
        public int Total;
        public int Add(int n) => Total += n;
    }

    public static class Ops
    {
        public static int Add(int a, int b) => a + b;
        public static int Square(int x) => x * x;
    }

    /// <summary>A class of the game that plugins derive from.</summary>
    public abstract class Entity
    {
        public int Id;
        public Vector2 Position;
        public Entity(int id) => Id = id;
        public abstract int Damage(int amount);
        public virtual string Describe() => "entity " + Id;
        public string Report() => Describe() + " damage " + Damage(10);
    }
}
