using System;
using System.Collections.Generic;

namespace SLSKDONET.Views.Avalonia.Controls
{
    /// <summary>
    /// Keeps the Genre Galaxy's planets apart. They orbit in opposite directions, so sooner or later one passed right
    /// over another and hid it. Each planet remembers how far it was pushed off its orbit and drifts back a little every
    /// frame, so two planets slide around each other instead of jumping from one side to the other.
    /// </summary>
    internal sealed class GenreGalaxySpacing
    {
        public const float Gap = 6f;
        private const float Keep = 0.94f; // of the push, per frame
        private const int Passes = 24;

        private readonly Dictionary<string, (float X, float Y)> _pushed = new();

        /// <summary>Moves the centres in <paramref name="planets"/> until no two overlap, inside the canvas. When there
        /// is no room for all of them they end up as far apart as it goes.</summary>
        public void Apply((string Key, float X, float Y, float Radius)[] planets, float width, float height)
        {
            var home = new (float X, float Y)[planets.Length];
            for (int i = 0; i < planets.Length; i++)
            {
                var p = planets[i];
                home[i] = (p.X, p.Y);
                if (_pushed.TryGetValue(p.Key, out var push)) planets[i] = p with { X = p.X + push.X * Keep, Y = p.Y + push.Y * Keep };
            }

            for (int pass = 0; pass < Passes; pass++)
            {
                bool moved = false;
                for (int i = 0; i < planets.Length; i++)
                    for (int j = i + 1; j < planets.Length; j++)
                    {
                        float dx = planets[j].X - planets[i].X, dy = planets[j].Y - planets[i].Y;
                        float distance = MathF.Sqrt(dx * dx + dy * dy), wanted = planets[i].Radius + planets[j].Radius + Gap;
                        if (distance >= wanted - 0.05f) continue;
                        if (distance < 0.01f) (dx, dy, distance) = (1f, 0f, 1f); // same spot: sideways, where there is room
                        float half = (wanted - MathF.Min(distance, wanted)) / 2f / distance;
                        planets[i] = planets[i] with { X = planets[i].X - dx * half, Y = planets[i].Y - dy * half };
                        planets[j] = planets[j] with { X = planets[j].X + dx * half, Y = planets[j].Y + dy * half };
                        moved = true;
                    }
                for (int i = 0; i < planets.Length; i++) planets[i] = Inside(planets[i], width, height);
                if (!moved) break;
            }

            _pushed.Clear();
            for (int i = 0; i < planets.Length; i++) _pushed[planets[i].Key] = (planets[i].X - home[i].X, planets[i].Y - home[i].Y);
        }

        private static (string Key, float X, float Y, float Radius) Inside((string Key, float X, float Y, float Radius) p, float width, float height) =>
            p with { X = Within(p.X, p.Radius, width), Y = Within(p.Y, p.Radius, height) };

        private static float Within(float value, float radius, float size) =>
            size <= radius * 2f ? size / 2f : Math.Clamp(value, radius, size - radius);
    }
}
