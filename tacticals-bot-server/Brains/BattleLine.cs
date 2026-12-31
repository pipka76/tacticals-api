using tacticals_api_server.Domain.Bots;

namespace tacticals_bot_server.Brains;

public enum Stance
{
    /// <summary>On the way, nobody known near.</summary>
    March,
    /// <summary>Waiting for those behind.</summary>
    Gather,
    /// <summary>Enemies near: stand and fight.</summary>
    Hold,
    /// <summary>Clearly stronger: close in on them.</summary>
    Press,
    /// <summary>Clearly weaker: back towards the guns.</summary>
    FallBack,
    /// <summary>A manned turret ahead: out of its reach while the tanks and guns see to it.</summary>
    KeepOff,
}

/// <summary>
/// Where the men of a group stand or are going to: two staggered ranks across the way they face, far
/// enough apart that one blast doesn't take several. A new line is a new order to everyone in it.
/// </summary>
public class BattleLine
{
    /// <summary>Between two men of a rank. A grenade kills within 6 m, a tank shell 7, a gun's 10.</summary>
    private const float SPACING = 10f;

    public readonly Stance Stance;
    public readonly int Number;
    public readonly double Since;
    public readonly BotPoint Middle;
    /// <summary>The way it faces, of length 1.</summary>
    public readonly BotPoint Facing;
    private readonly Dictionary<string, BotPoint> _places = new();

    public BattleLine(Stance stance, int number, double since, BotPoint middle, BotPoint facing, IEnumerable<BotUnit> men, Func<BotPoint, BotPoint> open)
    {
        (Stance, Number, Since, Middle, Facing) = (stance, number, since, middle, facing);
        // From left to right as they stand now, so that nobody has to cross over.
        var row = men.OrderBy(m => Across(m.Position)).ToList();
        int files = (row.Count + 1) / 2;
        // Whoever has a rocket stands behind his neighbour: he fires at what those in front see.
        for (int i = 0; i + 1 < row.Count; i += 2)
            if (row[i].HasRocket && !row[i + 1].HasRocket)
                (row[i], row[i + 1]) = (row[i + 1], row[i]);
        for (int i = 0; i < row.Count; i++)
        {
            int rank = i % 2;
            float across = (i / 2 - (files - 1) / 2f + rank * 0.5f) * SPACING;
            _places[row[i].Id] = open(At(rank * -SPACING, across));
        }
    }

    /// <summary>The spot so far ahead of the line's middle and so far to its right.</summary>
    public BotPoint At(float ahead, float across) =>
        new(Middle.X + Facing.X * ahead - Facing.Y * across, Middle.Y + Facing.Y * ahead + Facing.X * across);

    public bool TryGetPlace(string id, out BotPoint place) => _places.TryGetValue(id, out place);

    private float Across(BotPoint p) => -Facing.Y * (p.X - Middle.X) + Facing.X * (p.Y - Middle.Y);
}
