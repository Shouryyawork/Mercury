using System.Windows;

namespace Foldwell.Views;

internal static class GraphLayout
{
    internal static Point[] Seeds(int count)
    {
        var result = new Point[count];
        for (var i = 0; i < count; i++)
        {
            var angle = i * 2.399963 + .38;
            var radius = count == 1 ? 0 : 57 * Math.Sqrt(i + .75);
            result[i] = new Point(radius * Math.Cos(angle), radius * Math.Sin(angle));
        }
        return result;
    }

    internal static Point[] Solve(Point[] seeds, (int A, int B)[] edges, CancellationToken cancel)
    {
        var points = seeds.ToArray();
        var forces = new Vector[points.Length];
        const double cellSize = 150;
        for (var step = 0; step < 54; step++)
        {
            cancel.ThrowIfCancellationRequested();
            Array.Clear(forces);
            // Nearby nodes repel each other. The spatial buckets avoid scanning every pair in large graphs.
            var buckets = new Dictionary<(int, int), List<int>>();
            (int X, int Y) Cell(Point p) => ((int)Math.Floor(p.X / cellSize), (int)Math.Floor(p.Y / cellSize));
            for (var i = 0; i < points.Length; i++)
            {
                var cell = Cell(points[i]);
                for (var x = cell.X - 1; x <= cell.X + 1; x++)
                    for (var y = cell.Y - 1; y <= cell.Y + 1; y++)
                        if (buckets.TryGetValue((x, y), out var nearby))
                            foreach (var j in nearby)
                            {
                                var distance = points[i] - points[j];
                                var squared = Math.Max(1, distance.LengthSquared);
                                var force = distance * Math.Min(4, 63000 / (squared * Math.Sqrt(squared)));
                                forces[i] += force;
                                forces[j] -= force;
                            }
                if (!buckets.TryGetValue(cell, out var group))
                    buckets[cell] = group = new List<int>();
                group.Add(i);
            }
            foreach (var (a, b) in edges)
            {
                var delta = points[b] - points[a];
                var length = Math.Max(1, delta.Length);
                var spring = delta * ((length - 106) * .035 / length);
                forces[a] += spring;
                forces[b] -= spring;
            }
            var speed = 1 - step / 70.0;
            for (var i = 0; i < points.Length; i++)
            {
                var offset = forces[i] - new Vector(points[i].X, points[i].Y) * .004;
                if (offset.LengthSquared > 144)
                    offset *= 12 / offset.Length;
                points[i] += offset * speed;
            }
        }
        return points;
    }
}
