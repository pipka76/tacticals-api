using tacticals_api_server.Domain.Bots;

namespace tacticals_bot_server.Brains;

/// <summary>
/// Ways over the map (A* on its cells): round what is closed, and rather round a hill than over it.
/// Units walk straight between the points of a route and get round trees and each other themselves.
/// </summary>
public class RouteFinder(BotMap map)
{
    private const float SLOPE_COST = 3f;
    private const int MAX_POINTS = 50;

    /// <summary>
    /// Points to go through from <paramref name="from"/>, ending at <paramref name="to"/> or the
    /// nearest open ground to it. Straight there when no way is found.
    /// </summary>
    public List<BotPoint> Find(BotPoint from, BotPoint to)
    {
        int start = CellOf(from);
        int goal = NearestOpen(CellOf(to));
        var end = goal == CellOf(to) ? to : MiddleOf(goal);
        if (start == goal)
            return [end];

        var cost = new Dictionary<int, float> { [start] = 0f };
        var cameFrom = new Dictionary<int, int>();
        var done = new HashSet<int>();
        var open = new PriorityQueue<int, float>();
        open.Enqueue(start, 0f);
        while (open.TryDequeue(out int cell, out _))
        {
            if (cell == goal)
                break;
            if (!done.Add(cell))
                continue;

            int x = cell % map.Width, y = cell / map.Width;
            for (int dy = -1; dy <= 1; dy++)
            {
                for (int dx = -1; dx <= 1; dx++)
                {
                    if ((dx == 0 && dy == 0) || !IsOpen(x + dx, y + dy))
                        continue;
                    // Not through the gap between two closed corners.
                    if (dx != 0 && dy != 0 && (!IsOpen(x + dx, y) || !IsOpen(x, y + dy)))
                        continue;

                    int next = (y + dy) * map.Width + x + dx;
                    float length = map.CellSize * (dx != 0 && dy != 0 ? 1.414f : 1f);
                    float total = cost[cell] + length + SLOPE_COST * Math.Abs(map.Heights[next] - map.Heights[cell]);
                    if (cost.TryGetValue(next, out float known) && known <= total)
                        continue;
                    cost[next] = total;
                    cameFrom[next] = cell;
                    open.Enqueue(next, total + MiddleOf(next).DistanceTo(end));
                }
            }
        }
        if (!cameFrom.ContainsKey(goal))
            return [end];

        var points = new List<BotPoint> { end };
        for (int cell = cameFrom[goal]; cell != start; cell = cameFrom[cell])
            points.Add(MiddleOf(cell));
        points.Add(from);
        points.Reverse();

        var route = points;
        for (float tolerance = map.CellSize * 0.7f; route == points || route.Count > MAX_POINTS; tolerance *= 1.5f)
            route = Simplify(points, tolerance);
        route.RemoveAt(0);
        return route;
    }

    /// <summary><paramref name="point"/>, or the middle of the nearest open cell, kept on the map.</summary>
    public BotPoint OpenNear(BotPoint point)
    {
        int cell = CellOf(point);
        int open = NearestOpen(cell);
        bool inside = point.X >= 0 && point.Y >= 0 && point.X < map.Width * map.CellSize && point.Y < map.Height * map.CellSize;
        return open == cell && inside ? point : MiddleOf(open);
    }

    private bool IsOpen(int x, int y) => x >= 0 && y >= 0 && x < map.Width && y < map.Height && map.Passable[y * map.Width + x] == '1';

    private int CellOf(BotPoint p) =>
        Math.Clamp((int)(p.Y / map.CellSize), 0, map.Height - 1) * map.Width + Math.Clamp((int)(p.X / map.CellSize), 0, map.Width - 1);

    private BotPoint MiddleOf(int cell) => new((cell % map.Width + 0.5f) * map.CellSize, (cell / map.Width + 0.5f) * map.CellSize);

    private int NearestOpen(int cell)
    {
        int cx = cell % map.Width, cy = cell / map.Width;
        for (int r = 0; r < Math.Max(map.Width, map.Height); r++)
            for (int y = cy - r; y <= cy + r; y++)
                for (int x = cx - r; x <= cx + r; x++)
                    if (Math.Max(Math.Abs(x - cx), Math.Abs(y - cy)) == r && IsOpen(x, y))
                        return y * map.Width + x;
        return cell;
    }

    /// <summary>Ramer-Douglas-Peucker: leaves out what lies within the tolerance of the straight line.</summary>
    private static List<BotPoint> Simplify(List<BotPoint> points, float tolerance)
    {
        var keep = new bool[points.Count];
        keep[0] = keep[^1] = true;
        var spans = new Stack<(int First, int Last)>();
        spans.Push((0, points.Count - 1));
        while (spans.TryPop(out var span))
        {
            int furthest = -1;
            float most = tolerance;
            for (int i = span.First + 1; i < span.Last; i++)
            {
                float off = DistanceToLine(points[i], points[span.First], points[span.Last]);
                if (off <= most)
                    continue;
                most = off;
                furthest = i;
            }
            if (furthest < 0)
                continue;
            keep[furthest] = true;
            spans.Push((span.First, furthest));
            spans.Push((furthest, span.Last));
        }
        return points.Where((_, i) => keep[i]).ToList();
    }

    private static float DistanceToLine(BotPoint p, BotPoint a, BotPoint b)
    {
        float dx = b.X - a.X, dy = b.Y - a.Y;
        float length = MathF.Sqrt(dx * dx + dy * dy);
        return length < 0.01f ? p.DistanceTo(a) : Math.Abs(dx * (p.Y - a.Y) - dy * (p.X - a.X)) / length;
    }
}
