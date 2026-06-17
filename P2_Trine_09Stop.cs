using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Game.ClientState.Objects.SubKinds;
using Dalamud.Game.ClientState.Objects.Types;
using ECommons;
using ECommons.GameFunctions;
using ECommons.Hooks;
using ECommons.Hooks.ActionEffectTypes;
using Splatoon;
using Splatoon.Serializables;
using Splatoon.SplatoonScripting;

namespace SplatoonScriptsOfficial.Duties.Dawntrail.Dancing_Mad;

// 09STOP Trine - DPS/Healer only.
// Pick the right-most of the three outer #1 triangles (DPS/Healer side) and show only that direction.
// Destination: that direction, one step in from the edge (mid distance).
internal class P2_Trine_09Stop : SplatoonScript
{
    public override Metadata? Metadata => new(1, "09STOP edit (base: Garume)");
    public override HashSet<uint>? ValidTerritories => [TerritoryDancingMadUltimate];

    private const uint TerritoryDancingMadUltimate = 1363;
    private const uint TrineSetup = 47839;
    private const uint TrineWave = 47840;
    private const uint WingCleaveLeftOrRight = 47821;
    private const uint WingCleaveOtherSide = 47822;
    private const uint UltimateEmbrace = 49740;
    private const uint DefinitionOfInsanity = 47842;
    private const uint TrineTelegraphBaseIdA = 0x001EBFB2;
    private const uint TrineTelegraphBaseIdB = 0x001EBFB3;
    private const float TrineCenterToSideX = 2.886751f;
    private const float TrineCenterToPointX = 5.773502f;
    private const float TrineCenterToPointZ = 5.0f;
    private const float TrineSideLength = 10.0f;
    private const float TrineSideTolerance = 1.35f;
    private const float CloseTriangleCenterDistance = 15.275f;
    private const float MediumTriangleCenterDistance = 26.457f;
    private const float FarTriangleCenterDistance = 30.550f;
    private const float TrineExplosionClearance = 6.4f;
    private const float ArenaUsableRadius = 19.0f;

    private const float DpsHealerRadius = 14.0f;
    private const float DirectionalSearchRadius = 5.0f;
    private const float DirectionalSearchStep = 0.25f;
    private const float DirectionalMaxAngleDegrees = 32.0f;
    private const float DestinationRadius = 1.25f;
    private const float RouteArrowStartDistance = 2.0f;
    private const float RouteArrowEndPadding = 1.0f;
    private const float RouteArrowThickness = 18.0f;

    private static readonly int[] ExpectedWaveCounts = [9, 3, 9];
    private static readonly Vector3 ArenaCenter = new(100.0f, 0.0f, 100.0f);
    private static readonly Vector3 HalfRoomWestSafeDestination = new(97.0f, 0.0f, 100.0f);
    private static readonly Vector3 HalfRoomEastSafeDestination = new(103.0f, 0.0f, 100.0f);

    private static readonly InternationalString MainDescriptionText = new()
    {
        En = "09STOP Trine - shows ONLY the DPS/Healer direction (the right-side #1 triangle, one step in from the edge).",
        Jp = "09STOP Trine - DPS/Healer direction only."
    };

    private readonly List<Vector3> _currentWavePositions = [];
    private readonly HashSet<uint> _currentWaveSources = [];
    private readonly List<Vector3> _firstWavePositions = [];
    private readonly List<TelegraphTriangleSignal> _telegraphTriangles = [];
    private readonly HashSet<uint> _telegraphSignalSources = [];

    private bool _active;
    private bool _hasRoute;
    private int _currentWaveIndex;
    private int _noSourceSignals;
    private Vector3 _dpsHealerDestination;
    private Vector3 _dpsHealerDirection;
    private Vector3? _halfRoomDestination;

    private new IPlayerCharacter BasePlayer => global::Splatoon.Splatoon.BasePlayer;

    public override void OnSetup()
    {
        Controller.RegisterElement("Destination", new Element(0)
        {
            Enabled = false,
            radius = DestinationRadius,
            thicc = 5.0f,
            fillIntensity = 0.25f,
            color = 0xC800FF80,
            tether = true
        });
        Controller.RegisterElement("RouteArrow", new Element(2)
        {
            Enabled = false,
            radius = 0.0f,
            thicc = RouteArrowThickness,
            color = 0xC800FF80,
            LineEndB = LineEnd.Arrow
        });
    }

    public override void OnCombatStart() => ResetState();
    public override void OnReset() => ResetState();

    public override void OnDirectorUpdate(DirectorUpdateCategory category)
    {
        if (category.EqualsAny(DirectorUpdateCategory.Commence, DirectorUpdateCategory.Recommence,
                DirectorUpdateCategory.Wipe))
            ResetState();
    }

    public override void OnStartingCast(uint source, uint castId)
    {
        if (castId is UltimateEmbrace or DefinitionOfInsanity)
        {
            ClearActiveState();
            return;
        }

        if (castId == TrineSetup)
        {
            ClearActiveState();
            _active = true;
            return;
        }

        if (!_active) return;

        if (castId is WingCleaveLeftOrRight or WingCleaveOtherSide)
            SetHalfRoomSafeDestination(castId);
    }

    public override void OnActionEffectEvent(ActionEffectSet set)
    {
        if ((set.Action?.RowId ?? 0) != TrineWave) return;

        if (!_active)
        {
            ClearActiveState();
            _active = true;
        }

        AddCurrentWaveSource(set);
        TryCompleteCurrentWave();
    }

    public override void OnObjectEffect(uint target, uint data1, uint data2)
    {
        if (!_active) return;
        var obj = target.GetObject();
        CaptureTrineTelegraphSignal(target, obj, data1, data2);
    }

    public override void OnUpdate() => ApplyDisplay();

    public override void OnSettingsDraw()
    {
        ImGui.TextWrapped(MainDescriptionText.Get());
    }

    private void AddCurrentWaveSource(ActionEffectSet set)
    {
        var source = set.Source;
        if (source == null)
        {
            _noSourceSignals++;
            return;
        }

        if (!_currentWaveSources.Add(source.EntityId))
            return;

        var position = source.Position;
        if (_currentWavePositions.Any(existing => Vector3.DistanceSquared(existing, position) < 0.04f))
            return;

        _currentWavePositions.Add(position);
    }

    private void CaptureTrineTelegraphSignal(uint target, IGameObject? obj, uint data1, uint data2)
    {
        if (_telegraphTriangles.Count >= 7) return;
        if (data1 != 16 || data2 != 32 || obj == null || !IsTrineTelegraphObject(obj)) return;
        if (!_telegraphSignalSources.Add(target)) return;

        var position = NormalizeY(obj.Position);
        _telegraphTriangles.Add(new TelegraphTriangleSignal(_telegraphTriangles.Count + 1, obj.BaseId, position));

        TrySolveFromTelegraphs();
    }

    private void TryCompleteCurrentWave()
    {
        if (_currentWaveIndex < 0 || _currentWaveIndex >= ExpectedWaveCounts.Length) return;

        var observedCount = _currentWaveSources.Count + _noSourceSignals;
        if (observedCount < ExpectedWaveCounts[_currentWaveIndex]) return;

        if (_currentWaveIndex == 0)
        {
            _firstWavePositions.Clear();
            _firstWavePositions.AddRange(_currentWavePositions);
            SolveDpsHealerRoute(_firstWavePositions);
        }

        _currentWaveIndex++;
        _currentWavePositions.Clear();
        _currentWaveSources.Clear();
        _noSourceSignals = 0;
    }

    private void SetHalfRoomSafeDestination(uint castId)
    {
        var westSafe = castId == WingCleaveOtherSide;
        _halfRoomDestination = westSafe ? HalfRoomWestSafeDestination : HalfRoomEastSafeDestination;
    }

    private void TrySolveFromTelegraphs()
    {
        if (_hasRoute) return;
        if (!TryBuildFirstWaveTelegraphTriangles(out var firstTriangles)) return;
        SolveFromTriangles(firstTriangles);
    }

    private void SolveDpsHealerRoute(IReadOnlyList<Vector3> firstWavePositions)
    {
        if (_hasRoute) return;
        var firstTriangles = BuildFirstWaveTriangles(firstWavePositions);
        if (firstTriangles.Count != 3) return;
        SolveFromTriangles(firstTriangles);
    }

    private void SolveFromTriangles(IReadOnlyList<TrineTriangle> firstTriangles)
    {
        if (!TrySelectDpsHealerTriangle(firstTriangles, out var dpsHealerTriangle)) return;

        var direction = NormalizeXZ(dpsHealerTriangle.Center - ArenaCenter);
        if (direction == Vector3.Zero) return;

        var hazardPoints = BuildLaterHazardPoints();
        if (!TryFindDirectionalSafePoint(direction, DpsHealerRadius, hazardPoints, out var destination))
        {
            destination = NormalizeY(ArenaCenter + direction * DpsHealerRadius);
        }

        _dpsHealerDirection = direction;
        _dpsHealerDestination = destination;
        _hasRoute = true;
    }

    private static bool TrySelectDpsHealerTriangle(IReadOnlyList<TrineTriangle> firstTriangles,
        out TrineTriangle dpsHealerTriangle)
    {
        dpsHealerTriangle = TrineTriangle.Empty;
        if (firstTriangles.Count != 3) return false;

        var facing = NormalizeXZ(firstTriangles
            .Aggregate(Vector3.Zero, (acc, t) => acc + NormalizeXZ(t.Center - ArenaCenter)));
        if (facing == Vector3.Zero)
            facing = new Vector3(0.0f, 0.0f, -1.0f);

        var right = new Vector3(-facing.Z, 0.0f, facing.X);

        var ordered = firstTriangles
            .OrderBy(t => DotXZ(NormalizeXZ(t.Center - ArenaCenter), right))
            .ToList();

        dpsHealerTriangle = ordered[^1];
        return true;
    }

    private List<Vector3> BuildLaterHazardPoints()
    {
        var points = new List<Vector3>();
        if (TryBuildSecondWaveTelegraphTriangle(out var second))
            points.AddRange(second.Vertices);
        if (TryBuildThirdWaveTelegraphTriangles(out var thirds))
            points.AddRange(thirds.SelectMany(t => t.Vertices));
        return points;
    }

    private bool TryFindDirectionalSafePoint(Vector3 direction, float preferredRadius,
        IReadOnlyList<Vector3> hazardPoints, out Vector3 destination)
    {
        destination = Vector3.Zero;
        var normalizedDirection = NormalizeXZ(direction);
        if (normalizedDirection == Vector3.Zero) return false;
        if (hazardPoints.Count == 0) return false;

        var lateral = new Vector3(-normalizedDirection.Z, 0.0f, normalizedDirection.X);
        var minimumDot = MathF.Cos(DirectionalMaxAngleDegrees * MathF.PI / 180.0f);
        var best = Vector3.Zero;
        var bestScore = float.PositiveInfinity;

        for (var radialOffset = -DirectionalSearchRadius; radialOffset <= DirectionalSearchRadius + 0.001f;
             radialOffset += DirectionalSearchStep)
        {
            var radius = preferredRadius + radialOffset;
            if (radius < 0.5f || radius > ArenaUsableRadius) continue;

            for (var lateralOffset = -DirectionalSearchRadius; lateralOffset <= DirectionalSearchRadius + 0.001f;
                 lateralOffset += DirectionalSearchStep)
            {
                var candidate = NormalizeY(ArenaCenter + normalizedDirection * radius + lateral * lateralOffset);
                if (!IsInsideUsableArena(candidate)) continue;

                var candidateDirection = NormalizeXZ(candidate - ArenaCenter);
                if (candidateDirection == Vector3.Zero || DotXZ(candidateDirection, normalizedDirection) < minimumDot)
                    continue;

                var clearance = MinimumDistanceToPoints(candidate, hazardPoints);
                if (clearance < TrineExplosionClearance) continue;

                var score = MathF.Abs(radialOffset) + MathF.Abs(lateralOffset) * 1.25f - clearance * 0.02f;
                if (score >= bestScore) continue;

                best = candidate;
                bestScore = score;
            }
        }

        if (best == Vector3.Zero) return false;
        destination = best;
        return true;
    }

    private bool TryBuildSecondWaveTelegraphTriangle(out TrineTriangle triangle)
    {
        var secondSignal = _telegraphTriangles.FirstOrDefault(signal => signal.Order == 4);
        if (secondSignal.Order != 4)
        {
            triangle = TrineTriangle.Empty;
            return false;
        }
        return TryBuildTelegraphTriangle(secondSignal.Center, secondSignal.BaseId, out triangle);
    }

    private bool TryBuildFirstWaveTelegraphTriangles(out List<TrineTriangle> triangles)
    {
        var firstSignals = _telegraphTriangles
            .Where(signal => signal.Order is >= 1 and <= 3)
            .OrderBy(signal => signal.Order)
            .ToList();

        if (firstSignals.Count != 3)
        {
            triangles = [];
            return false;
        }

        triangles = [];
        foreach (var signal in firstSignals)
        {
            if (!TryBuildTelegraphTriangle(signal.Center, signal.BaseId, out var triangle))
            {
                triangles.Clear();
                return false;
            }
            triangles.Add(triangle);
        }
        return true;
    }

    private bool TryBuildThirdWaveTelegraphTriangles(out List<TrineTriangle> triangles)
    {
        var thirdSignals = _telegraphTriangles
            .Where(signal => signal.Order is >= 5 and <= 7)
            .OrderBy(signal => signal.Order)
            .ToList();

        if (thirdSignals.Count != 3)
        {
            triangles = [];
            return false;
        }

        triangles = [];
        foreach (var signal in thirdSignals)
        {
            if (!TryBuildTelegraphTriangle(signal.Center, signal.BaseId, out var triangle))
            {
                triangles.Clear();
                return false;
            }
            triangles.Add(triangle);
        }
        return true;
    }

    private static bool TryBuildTelegraphTriangle(Vector3 center, uint baseId, out TrineTriangle triangle)
    {
        var normalized = NormalizeY(center);
        triangle = baseId switch
        {
            TrineTelegraphBaseIdA => new TrineTriangle(
            [
                new Vector3(normalized.X + TrineCenterToPointX, 0.0f, normalized.Z),
                new Vector3(normalized.X - TrineCenterToSideX, 0.0f, normalized.Z + TrineCenterToPointZ),
                new Vector3(normalized.X - TrineCenterToSideX, 0.0f, normalized.Z - TrineCenterToPointZ)
            ]),
            TrineTelegraphBaseIdB => new TrineTriangle(
            [
                new Vector3(normalized.X - TrineCenterToPointX, 0.0f, normalized.Z),
                new Vector3(normalized.X + TrineCenterToSideX, 0.0f, normalized.Z + TrineCenterToPointZ),
                new Vector3(normalized.X + TrineCenterToSideX, 0.0f, normalized.Z - TrineCenterToPointZ)
            ]),
            _ => TrineTriangle.Empty
        };
        return !ReferenceEquals(triangle, TrineTriangle.Empty);
    }

    private static List<TrineTriangle> BuildFirstWaveTriangles(IReadOnlyList<Vector3> positions)
    {
        var uniquePositions = new List<Vector3>();
        foreach (var position in positions)
            AddUniquePosition(uniquePositions, NormalizeY(position));

        if (uniquePositions.Count != 9) return [];

        var candidates = new List<TrineTriangleCandidate>();
        for (var i = 0; i < uniquePositions.Count - 2; i++)
        for (var j = i + 1; j < uniquePositions.Count - 1; j++)
        for (var k = j + 1; k < uniquePositions.Count; k++)
        {
            if (!IsTrineTriangle(uniquePositions[i], uniquePositions[j], uniquePositions[k])) continue;
            candidates.Add(new TrineTriangleCandidate([i, j, k],
                new TrineTriangle([uniquePositions[i], uniquePositions[j], uniquePositions[k]])));
        }

        var bestScore = float.MaxValue;
        List<TrineTriangle>? bestTriangles = null;

        for (var i = 0; i < candidates.Count - 2; i++)
        for (var j = i + 1; j < candidates.Count - 1; j++)
        for (var k = j + 1; k < candidates.Count; k++)
        {
            if (!CoversEveryPositionOnce(candidates[i], candidates[j], candidates[k], uniquePositions.Count))
                continue;

            var triangles = new List<TrineTriangle>
                { candidates[i].Triangle, candidates[j].Triangle, candidates[k].Triangle };
            var distances = new[]
            {
                DistanceXZ(triangles[0].Center, triangles[1].Center),
                DistanceXZ(triangles[0].Center, triangles[2].Center),
                DistanceXZ(triangles[1].Center, triangles[2].Center)
            }.OrderBy(distance => distance).ToArray();

            var score = MathF.Abs(distances[0] - CloseTriangleCenterDistance) +
                        MathF.Abs(distances[1] - MediumTriangleCenterDistance) +
                        MathF.Abs(distances[2] - FarTriangleCenterDistance);

            if (score >= bestScore) continue;
            bestScore = score;
            bestTriangles = triangles;
        }

        return bestTriangles ?? [];
    }

    private static bool CoversEveryPositionOnce(TrineTriangleCandidate a, TrineTriangleCandidate b,
        TrineTriangleCandidate c, int positionCount)
    {
        var counts = new int[positionCount];
        foreach (var index in a.Indices.Concat(b.Indices).Concat(c.Indices))
            counts[index]++;
        return counts.All(count => count == 1);
    }

    private static bool IsTrineTriangle(Vector3 a, Vector3 b, Vector3 c) =>
        IsTrineSide(a, b) && IsTrineSide(a, c) && IsTrineSide(b, c);

    private static bool IsTrineSide(Vector3 a, Vector3 b) =>
        MathF.Abs(DistanceXZ(a, b) - TrineSideLength) <= TrineSideTolerance;

    private static float DistanceXZ(Vector3 a, Vector3 b) => MathF.Sqrt(DistanceSquaredXZ(a, b));

    private static float DistanceSquaredXZ(Vector3 a, Vector3 b)
    {
        var x = a.X - b.X;
        var z = a.Z - b.Z;
        return x * x + z * z;
    }

    private static float MinimumDistanceToPoints(Vector3 point, IReadOnlyList<Vector3> hazardPoints)
    {
        if (hazardPoints.Count == 0) return float.PositiveInfinity;
        var minimum = float.PositiveInfinity;
        foreach (var hazardPoint in hazardPoints)
            minimum = MathF.Min(minimum, DistanceXZ(point, hazardPoint));
        return minimum;
    }

    private static Vector3 NormalizeXZ(Vector3 vector)
    {
        var length = MathF.Sqrt(vector.X * vector.X + vector.Z * vector.Z);
        if (length < 0.001f) return Vector3.Zero;
        return new Vector3(vector.X / length, 0.0f, vector.Z / length);
    }

    private static float DotXZ(Vector3 a, Vector3 b) => a.X * b.X + a.Z * b.Z;

    private static bool IsInsideUsableArena(Vector3 position) =>
        DistanceXZ(position, ArenaCenter) <= ArenaUsableRadius;

    private static Vector3 NormalizeY(Vector3 position) => new(position.X, 0.0f, position.Z);

    private static void AddUniquePosition(List<Vector3> positions, Vector3 candidate)
    {
        if (positions.Any(existing => Vector3.DistanceSquared(existing, candidate) < 0.04f))
            return;
        positions.Add(candidate);
    }

    private static bool IsTrineTelegraphObject(IGameObject obj) =>
        obj.BaseId is TrineTelegraphBaseIdA or TrineTelegraphBaseIdB;

    private void ApplyDisplay()
    {
        Controller.GetRegisteredElements().Each(element => element.Value.Enabled = false);

        var me = BasePlayer;
        if (me == null || !_active) return;

        if (_halfRoomDestination.HasValue && !_hasRoute &&
            Controller.TryGetElementByName("Destination", out var half))
        {
            half.Enabled = true;
            half.SetRefPosition(_halfRoomDestination.Value);
            half.color = GetRainbowColor();
            half.overlayText = "";
            return;
        }

        if (!_hasRoute) return;

        if (Controller.TryGetElementByName("RouteArrow", out var arrow))
            ShowRouteArrow(arrow, _dpsHealerDestination, 0xC800FF80);

        if (Controller.TryGetElementByName("Destination", out var dest))
        {
            dest.Enabled = true;
            dest.SetRefPosition(_dpsHealerDestination);
            dest.radius = DestinationRadius;
            dest.color = GetRainbowColor();
            dest.overlayText = "";
        }
    }

    private void ShowRouteArrow(Element element, Vector3 destination, uint color)
    {
        var direction = NormalizeXZ(destination - ArenaCenter);
        if (direction == Vector3.Zero) return;

        var distance = DistanceXZ(ArenaCenter, destination);
        var startDistance = MathF.Min(RouteArrowStartDistance, distance * 0.4f);
        var endPadding = MathF.Min(RouteArrowEndPadding, MathF.Max(0.0f, distance - startDistance) * 0.3f);
        var start = ArenaCenter + direction * startDistance;
        var end = destination - direction * endPadding;

        if (DistanceSquaredXZ(start, end) < 0.25f)
        {
            start = ArenaCenter;
            end = destination;
        }

        element.Enabled = true;
        element.SetRefPosition(start);
        element.SetOffPosition(end);
        element.color = color;
        element.overlayText = "";
    }

    private static uint GetRainbowColor()
    {
        var hue = Environment.TickCount64 % 4000L / 4000.0f;
        var (red, green, blue) = HsvToRgb(hue, 0.9f, 1.0f);
        return 0xC8000000u |
               ((uint)Math.Clamp((int)MathF.Round(red * 255.0f), 0, 255) << 16) |
               ((uint)Math.Clamp((int)MathF.Round(green * 255.0f), 0, 255) << 8) |
               (uint)Math.Clamp((int)MathF.Round(blue * 255.0f), 0, 255);
    }

    private static (float Red, float Green, float Blue) HsvToRgb(float hue, float saturation, float value)
    {
        var sector = hue * 6.0f;
        var index = (int)MathF.Floor(sector);
        var fraction = sector - index;
        var p = value * (1.0f - saturation);
        var q = value * (1.0f - saturation * fraction);
        var t = value * (1.0f - saturation * (1.0f - fraction));

        return (index % 6) switch
        {
            0 => (value, t, p),
            1 => (q, value, p),
            2 => (p, value, t),
            3 => (p, q, value),
            4 => (t, p, value),
            _ => (value, p, q)
        };
    }

    private void ResetState() => ClearActiveState();

    private void ClearActiveState()
    {
        _active = false;
        _hasRoute = false;
        _currentWaveIndex = 0;
        _noSourceSignals = 0;
        _dpsHealerDestination = Vector3.Zero;
        _dpsHealerDirection = Vector3.Zero;
        _halfRoomDestination = null;
        _currentWavePositions.Clear();
        _currentWaveSources.Clear();
        _firstWavePositions.Clear();
        _telegraphTriangles.Clear();
        _telegraphSignalSources.Clear();
        Controller.GetRegisteredElements().Each(element => element.Value.Enabled = false);
    }

    private readonly struct TelegraphTriangleSignal
    {
        public TelegraphTriangleSignal(int order, uint baseId, Vector3 center)
        {
            Order = order;
            BaseId = baseId;
            Center = center;
        }

        public int Order { get; }
        public uint BaseId { get; }
        public Vector3 Center { get; }
    }

    private sealed class TrineTriangle
    {
        public static readonly TrineTriangle Empty = new([]);

        public TrineTriangle(List<Vector3> vertices)
        {
            Vertices = vertices;
            Center = vertices.Count == 0
                ? Vector3.Zero
                : new Vector3(vertices.Average(vertex => vertex.X), 0.0f, vertices.Average(vertex => vertex.Z));
        }

        public List<Vector3> Vertices { get; }
        public Vector3 Center { get; }
    }

    private readonly struct TrineTriangleCandidate
    {
        public TrineTriangleCandidate(int[] indices, TrineTriangle triangle)
        {
            Indices = indices;
            Triangle = triangle;
        }

        public int[] Indices { get; }
        public TrineTriangle Triangle { get; }
    }
}
