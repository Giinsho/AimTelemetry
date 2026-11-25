namespace AimTelemetry.Shared.Models;

/// <summary>
/// Computes 2D spatial heatmaps and per-point local density values using an exact
/// k-Nearest Neighbor (k-NN) search accelerated by a 2D KD-Tree in aspect-preserving space.
/// </summary>
public static class NearestNeighborHeatmap
{
    private const double Epsilon = 0.006;
    private const double EpsilonSq = Epsilon * Epsilon;

    /// <summary>
    /// Generates a [rows, cols] heatmap matrix from normalized [0..1] mouse coordinates
    /// using k-Nearest Neighbor (k-NN) inverse-distance density estimation.
    /// Row 0 represents the top of the screen (normY = 0) and row (rows - 1) the bottom (normY = 1).
    /// </summary>
    public static double[,] BuildGrid(
        IReadOnlyList<(double NormX, double NormY)> points,
        int rows,
        int cols,
        int k = TelemetryConstants.DefaultKnnNeighbors,
        double aspectRatio = 16.0 / 9.0,
        double maxRadius = 0.055,
        int maxReferencePoints = 4000)
    {
        var grid = new double[rows, cols];
        if (points.Count == 0 || rows <= 0 || cols <= 0)
        {
            return grid;
        }

        var safeAspect = aspectRatio > 0.1 ? aspectRatio : 16.0 / 9.0;
        var isoPoints = SubsampleToIsotropic(points, safeAspect, maxReferencePoints);
        var tree = new KdTree2D(isoPoints);
        var kEff = Math.Clamp(k, 1, isoPoints.Length);
        var bestSqDists = new double[kEff];

        var rawValues = new List<double>(rows * cols / 4);
        var maxRaw = 0.0;

        for (var r = 0; r < rows; r++)
        {
            var ny = (r + 0.5) / rows;
            for (var c = 0; c < cols; c++)
            {
                var nx = (c + 0.5) / cols;
                var qx = nx * safeAspect;
                var qy = ny;

                var found = tree.FindKNearestSqDistances(qx, qy, kEff, bestSqDists);
                if (found == 0)
                {
                    continue;
                }

                var d1 = Math.Sqrt(bestSqDists[0]);
                if (d1 >= maxRadius)
                {
                    continue;
                }

                var sumSq = 0.0;
                for (var i = 0; i < found; i++)
                {
                    sumSq += bestSqDists[i];
                }

                var meanSq = sumSq / found;
                var falloff = 1.0 - (d1 / maxRadius);
                falloff = falloff * falloff * falloff;

                var density = (1.0 / (meanSq + EpsilonSq)) * falloff;
                var val = Math.Pow(density, 0.45);
                grid[r, c] = val;

                if (val > 0)
                {
                    rawValues.Add(val);
                    if (val > maxRaw)
                    {
                        maxRaw = val;
                    }
                }
            }
        }

        if (maxRaw <= 0 || rawValues.Count == 0)
        {
            return grid;
        }

        // Normalize intensity to [0..100] using the 99th percentile so brief stationary pauses
        // do not wash out active tracking paths.
        rawValues.Sort();
        var scaleRef = rawValues[(int)Math.Clamp((rawValues.Count - 1) * 0.99, 0, rawValues.Count - 1)];
        if (scaleRef <= 1e-12)
        {
            scaleRef = maxRaw;
        }

        for (var r = 0; r < rows; r++)
        {
            for (var c = 0; c < cols; c++)
            {
                if (grid[r, c] > 0)
                {
                    grid[r, c] = Math.Clamp((grid[r, c] / scaleRef) * 100.0, 0.0, 100.0);
                }
            }
        }

        return grid;
    }

    /// <summary>
    /// Computes normalized [0..1] k-Nearest Neighbor spatial density at every input point,
    /// used to color mouse trajectory line segments like a heatmap.
    /// </summary>
    public static double[] ComputePointDensities(
        IReadOnlyList<(double NormX, double NormY)> points,
        int k = TelemetryConstants.DefaultKnnNeighbors,
        double aspectRatio = 16.0 / 9.0,
        int maxReferencePoints = 4000)
    {
        var count = points.Count;
        var result = new double[count];
        if (count == 0)
        {
            return result;
        }

        if (count == 1)
        {
            result[0] = 0.5;
            return result;
        }

        var safeAspect = aspectRatio > 0.1 ? aspectRatio : 16.0 / 9.0;
        var isoRef = SubsampleToIsotropic(points, safeAspect, maxReferencePoints);
        var tree = new KdTree2D(isoRef);

        var kEff = Math.Clamp(k, 1, isoRef.Length);
        var bestSqDists = new double[kEff];
        var raw = new double[count];

        for (var i = 0; i < count; i++)
        {
            var qx = Math.Clamp(points[i].NormX, 0.0, 1.0) * safeAspect;
            var qy = Math.Clamp(points[i].NormY, 0.0, 1.0);
            var found = tree.FindKNearestSqDistances(qx, qy, kEff, bestSqDists);
            if (found == 0)
            {
                raw[i] = 0;
                continue;
            }

            var sumSq = 0.0;
            for (var j = 0; j < found; j++)
            {
                sumSq += bestSqDists[j];
            }

            var meanSq = sumSq / found;
            var density = 1.0 / (meanSq + EpsilonSq);
            raw[i] = Math.Log(1.0 + (density * 0.01));
        }

        NormalizeRobust(raw, result);
        return result;
    }

    /// <summary>
    /// Computes normalized [0..1] segment speeds (px/sec) along a trajectory for speed-colored line maps.
    /// Returns both normalized intensities [0..1] and the 98th percentile speed scale (px/sec).
    /// </summary>
    public static (double[] Normalized, double MaxScalePxPerSec) ComputeSegmentSpeeds(
        IReadOnlyList<MouseTrajectoryPoint> points,
        int displayWidth,
        int displayHeight)
    {
        if (points.Count < 2)
        {
            return ([], 0);
        }

        var segCount = points.Count - 1;
        var rawSpeeds = new double[segCount];

        for (var i = 0; i < segCount; i++)
        {
            var p0 = points[i];
            var p1 = points[i + 1];
            var dxPx = (p1.NormX - p0.NormX) * displayWidth;
            var dyPx = (p1.NormY - p0.NormY) * displayHeight;
            var distPx = Math.Sqrt((dxPx * dxPx) + (dyPx * dyPx));
            var dtSec = Math.Max((p1.TimestampUs - p0.TimestampUs) / 1_000_000.0, 0.0005);
            rawSpeeds[i] = distPx / dtSec;
        }

        var sorted = (double[])rawSpeeds.Clone();
        Array.Sort(sorted);
        var p98 = sorted[(int)Math.Clamp((sorted.Length - 1) * 0.98, 0, sorted.Length - 1)];
        var maxScale = p98 > 1e-6 ? p98 : sorted[^1];

        var normalized = new double[segCount];
        if (maxScale <= 1e-6)
        {
            return (normalized, 0);
        }

        var logScale = Math.Log(1.0 + maxScale);
        for (var i = 0; i < segCount; i++)
        {
            normalized[i] = Math.Clamp(Math.Log(1.0 + rawSpeeds[i]) / logScale, 0.0, 1.0);
        }

        return (normalized, maxScale);
    }

    private static void NormalizeRobust(double[] raw, double[] output)
    {
        var sorted = (double[])raw.Clone();
        Array.Sort(sorted);

        var low = sorted[(int)Math.Clamp((sorted.Length - 1) * 0.02, 0, sorted.Length - 1)];
        var high = sorted[(int)Math.Clamp((sorted.Length - 1) * 0.98, 0, sorted.Length - 1)];
        var span = high - low;

        if (span <= 1e-12)
        {
            low = sorted[0];
            high = sorted[^1];
            span = high - low;
        }

        if (span <= 1e-12)
        {
            Array.Fill(output, 0.5);
            return;
        }

        for (var i = 0; i < raw.Length; i++)
        {
            output[i] = Math.Clamp((raw[i] - low) / span, 0.0, 1.0);
        }
    }

    private static (double X, double Y)[] SubsampleToIsotropic(
        IReadOnlyList<(double NormX, double NormY)> points,
        double aspectRatio,
        int maxReferencePoints)
    {
        var count = points.Count;
        if (count <= maxReferencePoints)
        {
            var all = new (double X, double Y)[count];
            for (var i = 0; i < count; i++)
            {
                all[i] = (Math.Clamp(points[i].NormX, 0.0, 1.0) * aspectRatio, Math.Clamp(points[i].NormY, 0.0, 1.0));
            }
            return all;
        }

        var sampled = new (double X, double Y)[maxReferencePoints];
        var step = (double)(count - 1) / (maxReferencePoints - 1);
        for (var i = 0; i < maxReferencePoints; i++)
        {
            var idx = (int)Math.Round(i * step);
            var pt = points[idx];
            sampled[i] = (Math.Clamp(pt.NormX, 0.0, 1.0) * aspectRatio, Math.Clamp(pt.NormY, 0.0, 1.0));
        }

        return sampled;
    }

    /// <summary>
    /// Compact array-backed 2D KD-Tree supporting exact k-Nearest Neighbor queries
    /// with zero per-query heap allocations.
    /// </summary>
    private sealed class KdTree2D
    {
        private readonly struct Node
        {
            public readonly double X;
            public readonly double Y;
            public readonly int Left;
            public readonly int Right;
            public readonly byte Axis;

            public Node(double x, double y, int left, int right, byte axis)
            {
                X = x;
                Y = y;
                Left = left;
                Right = right;
                Axis = axis;
            }
        }

        private readonly Node[] _nodes;
        private readonly int _root;
        private int _nextNodeIndex;

        public KdTree2D((double X, double Y)[] points)
        {
            var copy = ((double X, double Y)[])points.Clone();
            _nodes = new Node[copy.Length];
            _root = Build(copy, 0, copy.Length - 1, 0);
        }

        private int Build((double X, double Y)[] pts, int left, int right, int depth)
        {
            if (left > right)
            {
                return -1;
            }

            var axis = (byte)(depth & 1);
            var len = right - left + 1;
            if (len > 1)
            {
                Array.Sort(pts, left, len, axis == 0 ? XComparer.Instance : YComparer.Instance);
            }

            var mid = left + (len / 2);
            var nodeIdx = _nextNodeIndex++;
            var leftChild = Build(pts, left, mid - 1, depth + 1);
            var rightChild = Build(pts, mid + 1, right, depth + 1);

            _nodes[nodeIdx] = new Node(pts[mid].X, pts[mid].Y, leftChild, rightChild, axis);
            return nodeIdx;
        }

        /// <summary>
        /// Populates <paramref name="bestSqDistances"/> in ascending order with the squared Euclidean distances
        /// to the up-to-<paramref name="k"/> nearest points. Returns the number of neighbors found.
        /// </summary>
        public int FindKNearestSqDistances(double qx, double qy, int k, double[] bestSqDistances)
        {
            if (_root < 0 || k <= 0)
            {
                return 0;
            }

            var count = 0;
            Search(_root, qx, qy, k, bestSqDistances, ref count);
            return count;
        }

        private void Search(int nodeIdx, double qx, double qy, int k, double[] bestSq, ref int count)
        {
            if (nodeIdx < 0)
            {
                return;
            }

            ref readonly var node = ref _nodes[nodeIdx];
            var dx = qx - node.X;
            var dy = qy - node.Y;
            var distSq = (dx * dx) + (dy * dy);

            if (count < k || distSq < bestSq[count - 1])
            {
                var insertPos = count < k ? count++ : k - 1;
                while (insertPos > 0 && bestSq[insertPos - 1] > distSq)
                {
                    bestSq[insertPos] = bestSq[insertPos - 1];
                    insertPos--;
                }
                bestSq[insertPos] = distSq;
            }

            var diff = node.Axis == 0 ? dx : dy;
            var near = diff <= 0 ? node.Left : node.Right;
            var far = diff <= 0 ? node.Right : node.Left;

            if (near >= 0)
            {
                Search(near, qx, qy, k, bestSq, ref count);
            }

            if (far >= 0 && (count < k || (diff * diff) < bestSq[count - 1]))
            {
                Search(far, qx, qy, k, bestSq, ref count);
            }
        }

        private sealed class XComparer : IComparer<(double X, double Y)>
        {
            public static readonly XComparer Instance = new();
            public int Compare((double X, double Y) a, (double X, double Y) b) => a.X.CompareTo(b.X);
        }

        private sealed class YComparer : IComparer<(double X, double Y)>
        {
            public static readonly YComparer Instance = new();
            public int Compare((double X, double Y) a, (double X, double Y) b) => a.Y.CompareTo(b.Y);
        }
    }
}
