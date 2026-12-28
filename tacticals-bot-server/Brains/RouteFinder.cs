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
    /// <summary>The flat ring along the sea, in cells: with nothing to climb it would be the way to everywhere.</summary>
    private const int COAST = 8;
    private const float COAST_COST = 2f;
    /// <summary>Cells between two random values of a taste, and the most one adds to a cell's cost.</summary>
    private const int TASTE_STEP = 10;
    private const float TASTE_COST = 1.5f;

    public BotPoint Middle => new(map.Width * map.CellSize / 2, map.Height * map.CellSize / 2);

    /// <summary>
    /// A random liking for some parts of the map over others, for <see cref="Find"/>: with each one the
    /// ways between the same two places differ. Mostly it keeps off the coast.
    /// </summary>
    public float[] PickTaste(Random random, bool likesCoast)
    {
        int columns = map.Width / TASTE_STEP + 2, rows = map.Height / TASTE_STEP + 2;
        var values = new float[columns * rows];
        for (int i = 0; i < values.Length; i++)
            values[i] = random.NextSingle() * TASTE_COST;

        var taste = new float[map.Width * map.Height];
        for (int y = 0; y < map.Height; y++)
        {
            for (int x = 0; x < map.Width; x++)
            {
                int at = y / TASTE_STEP * columns + x / TASTE_STEP;
                float fx = x % TASTE_STEP / (float)TASTE_STEP, fy = y % TASTE_STEP / (float)TASTE_STEP;
                float above = values[at] + (values[at + 1] - values[at]) * fx;
                float below = values[at + columns] + (values[at + columns + 1] - values[at + columns]) * fx;
                int edge = Math.Min(Math.Min(x, y), Math.Min(map.Width - 1 - x, map.Height - 1 - y));
                taste[y * map.Width + x] = above + (below - above) * fy + (edge < COAST && !likesCoast ? COAST_COST : 0f);
            }
        }
        return taste;
    }

    /// <summary>
    /// A shell leaves the gun flat, the flatter the nearer its target, and bursts on the first trunk:
    /// it is over the trees (12 m) only after so many metres, divided by the distance to the target.
    /// </summary>
    private const float SHELL_CLIMB = 10000f;
    private const float FOREST_COST = 4f;
    /// <summary>How far to look for a place for a gun, in cells.</summary>
    private const int CLEARING_REACH = 14;

    /// <summary>The same taste, but round the forests: for guns, which have to stop and fire anywhere on their way.</summary>
    public float[] AvoidForest(float[]? taste) =>
        Enumerable.Range(0, map.Forest.Length).Select(i => (taste?[i] ?? 0f) + (map.Forest[i] == '1' ? FOREST_COST : 0f)).ToArray();

    /// <summary>Whether a gun there has no trees about it, nor before its barrel where the shell is still low.</summary>
    public bool CanShell(BotPoint gun, BotPoint target)
    {
        int cell = CellOf(gun);
        for (int dy = -1; dy <= 1; dy++)
            for (int dx = -1; dx <= 1; dx++)
                if (IsForest(cell % map.Width + dx, cell / map.Width + dy))
                    return false;
        float distance = gun.DistanceTo(target);
        float low = distance < 1f ? 0f : Math.Min(SHELL_CLIMB / distance, distance);
        for (float along = map.CellSize; along < low; along += map.CellSize / 2)
        {
            var at = new BotPoint(gun.X + (target.X - gun.X) * along / distance, gun.Y + (target.Y - gun.Y) * along / distance);
            if (IsForest((int)(at.X / map.CellSize), (int)(at.Y / map.CellSize)))
                return false;
        }
        return true;
    }

    /// <summary>The nearest place to <paramref name="point"/> from which a gun can shell the target, at most so far from it.</summary>
    public BotPoint ClearingNear(BotPoint point, BotPoint target, float range = float.PositiveInfinity)
    {
        var open = OpenNear(point);
        if (CanShell(open, target) && open.DistanceTo(target) <= range)
            return open;
        int cell = CellOf(open), cx = cell % map.Width, cy = cell / map.Width;
        BotPoint? best = null;
        for (int y = cy - CLEARING_REACH; y <= cy + CLEARING_REACH; y++)
        {
            for (int x = cx - CLEARING_REACH; x <= cx + CLEARING_REACH; x++)
            {
                if (!IsOpen(x, y))
                    continue;
                var at = MiddleOf(y * map.Width + x);
                if ((best == null || at.DistanceTo(point) < best.Value.DistanceTo(point)) && at.DistanceTo(target) <= range && CanShell(at, target))
                    best = at;
            }
        }
        return best ?? open;
    }

    private bool IsForest(int x, int y) => x >= 0 && y >= 0 && x < map.Width && y < map.Height && map.Forest[y * map.Width + x] == '1';

    /// <summary>A point kept off the coast.</summary>
    public BotPoint Inland(BotPoint p)
    {
        float edge = COAST * map.CellSize;
        return OpenNear(new BotPoint(Math.Clamp(p.X, edge, map.Width * map.CellSize - edge), Math.Clamp(p.Y, edge, map.Height * map.CellSize - edge)));
    }

    /// <summary>
    /// Points to go through from <paramref name="from"/>, ending at <paramref name="to"/> or the
    /// nearest open ground to it. Straight there when no way is found.
    /// </summary>
    public List<BotPoint> Find(BotPoint from, BotPoint to, float[]? taste = null)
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
                    float length = map.CellSize * (dx != 0 && dy != 0 ? 1.414f : 1f) * (1f + (taste?[next] ?? 0f));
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
