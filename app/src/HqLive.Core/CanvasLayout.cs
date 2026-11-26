using System.Numerics;

namespace HqLive.Core;

public sealed record CanvasLayoutNode(string Id, string? ParentId, string? Machine, float Radius);

public sealed class CanvasLayout(int seed = 0)
{
    public const float SettledEnergy = .01f;
    public const float MachineOffset = 250;
    private const float Clearance = 6;

    private sealed class Body(CanvasLayoutNode node, Vector2 position)
    {
        public CanvasLayoutNode Node = node;
        public Vector2 Position = position;
        public Body Root = null!;
    }

    private readonly Dictionary<string, Body> bodies = [];
    private Body[] ordered = [];
    private Vector2[] forces = [];
    private Vector2[] previousPositions = [];
    private float cooling = 1;

    public Vector2 Position(string id) => bodies[id].Position;

    public bool Synchronize(IReadOnlyList<CanvasLayoutNode> nodes, IReadOnlyDictionary<string, Vector2>? saved = null)
    {
        bool changed = false;
        var ids = nodes.Select(node => node.Id).ToHashSet();
        foreach (string id in bodies.Keys.Where(id => !ids.Contains(id)).ToArray())
            changed |= bodies.Remove(id);
        foreach (var node in nodes)
        {
            if (bodies.TryGetValue(node.Id, out var body))
            {
                changed |= body.Node != node;
                body.Node = node;
                continue;
            }
            var position = saved?.GetValueOrDefault(node.Id, new(float.NaN)) ?? new Vector2(float.NaN);
            if (!float.IsFinite(position.X) || !float.IsFinite(position.Y))
            {
                var direction = Direction(node.Id);
                if (node.ParentId is { } parentId && bodies.TryGetValue(parentId, out var parent))
                    position = parent.Position + direction * (12 + node.Radius + parent.Node.Radius);
                else position = Anchor(node) + direction * 45;
            }
            bodies.Add(node.Id, new(node, position));
            changed = true;
        }
        if (changed)
        {
            cooling = 1;
            ordered = nodes.Select(node => bodies[node.Id]).ToArray();
            forces = new Vector2[ordered.Length];
            previousPositions = new Vector2[ordered.Length];
            foreach (var body in ordered)
            {
                var root = body;
                // CanvasTree supplies an acyclic forest; bound the walk for external inputs.
                for (int depth = 0; depth < ordered.Length && root.Node.ParentId is { } id &&
                    bodies.TryGetValue(id, out var parent); depth++)
                    root = parent;
                body.Root = root;
            }
        }
        return changed;
    }

    public float Step()
    {
        if (ordered.Length == 0) return 0;
        Array.Clear(forces);
        for (int i = 0; i < ordered.Length; i++)
        {
            var a = ordered[i];
            if (a.Node.ParentId is null) forces[i] += (Anchor(a.Node) - a.Position) * .028f;
            for (int j = i + 1; j < ordered.Length; j++)
            {
                var b = ordered[j];
                Vector2 delta = b.Position - a.Position;
                float distance = delta.Length();
                Vector2 direction = distance > .001f ? delta / distance : Direction(a.Node.Id);
                float radii = a.Node.Radius + b.Node.Radius;
                bool sameTree = a.Root == b.Root;
                float force = -(sameTree ? 15000 : 85000) / (distance * distance + 1800);
                if (a.Node.ParentId == b.Node.Id || b.Node.ParentId == a.Node.Id)
                    force += .05f * (distance - (110 + radii));
                else if (sameTree)
                    force += .009f * (distance - (110 + radii));
                forces[i] += direction * force;
                forces[j] -= direction * force;
            }
        }
        for (int i = 0; i < ordered.Length; i++)
        {
            var body = ordered[i];
            previousPositions[i] = body.Position;
            // An overdamped step keeps collision corrections from becoming momentum.
            body.Position += forces[i] * (2 * cooling);
            KeepRootInRegion(body);
        }
        // Resolve both pieces of each footprint after integrating the forces.
        for (int pass = 0; pass < 6; pass++)
        {
            bool adjusted = false;
            for (int i = 0; i < ordered.Length; i++)
                for (int j = i + 1; j < ordered.Length; j++)
                    adjusted |= Separate(ordered[i], ordered[j]);
            if (!adjusted) break;
        }

        // Cooling guarantees the simulation settles even when forces and collisions disagree.
        cooling = Math.Max(0, cooling * .98f);
        float energy = 0;
        for (int i = 0; i < ordered.Length; i++)
        {
            var body = ordered[i];
            energy += Vector2.DistanceSquared(body.Position, previousPositions[i]);
        }
        return energy / ordered.Length;
    }

    private bool Separate(Body a, Body b)
    {
        float aRadius = a.Node.Radius, bRadius = b.Node.Radius;
        Vector2 delta = b.Position - a.Position;
        float distance = delta.Length(), minimum = aRadius + bRadius + Clearance;
        bool adjusted = false;
        if (distance < minimum - .01f)
            MoveApart((distance > .001f ? delta / distance : Direction(a.Node.Id)) * (minimum - distance));
        MoveApart(CanvasLabelBox.Below(a.Position, aRadius).SeparateCircle(b.Position, bRadius + Clearance));
        MoveApart(-CanvasLabelBox.Below(b.Position, bRadius).SeparateCircle(a.Position, aRadius + Clearance));
        MoveApart(CanvasLabelBox.Below(a.Position, aRadius).SeparateLabel(
            CanvasLabelBox.Below(b.Position, bRadius), Clearance));
        return adjusted;

        void MoveApart(Vector2 separation)
        {
            if (separation.LengthSquared() <= .0001f) return;
            var split = separation / 2;
            a.Position -= split;
            b.Position += split;
            // Transfer any movement blocked by a region boundary to the other body.
            b.Position += KeepRootInRegion(a);
            a.Position += KeepRootInRegion(b);
            KeepRootInRegion(a);
            adjusted = true;
        }
    }

    private static Vector2 KeepRootInRegion(Body body)
    {
        if (body.Root != body) return Vector2.Zero;
        float x = body.Position.X, radius = body.Node.Radius;
        body.Position.X = body.Node.Machine == "B" ? Math.Max(radius, x) : Math.Min(-radius, x);
        return new(body.Position.X - x, 0);
    }

    private static Vector2 Anchor(CanvasLayoutNode node) => new(node.Machine == "B" ? MachineOffset : -MachineOffset, 0);

    private Vector2 Direction(string id)
    {
        uint hash = unchecked((uint)seed ^ 2166136261);
        foreach (char letter in id) hash = unchecked((hash ^ letter) * 16777619);
        float angle = (hash % 65536) * MathF.Tau / 65536;
        return new(MathF.Cos(angle), MathF.Sin(angle));
    }
}
