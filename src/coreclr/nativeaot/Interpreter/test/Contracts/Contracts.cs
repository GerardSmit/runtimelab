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
