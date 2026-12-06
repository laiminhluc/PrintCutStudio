using PrintCutStudio.Core.Models;

namespace PrintCutStudio.Core.Services;

/// <summary>
/// Applies blade overcut extension to closed vector paths purely in millimeter space.
/// </summary>
public static class OvercutProcessor
{
    private const double Epsilon = 1e-6;

    /// <summary>
    /// Expands a polyline into its final toolpath points in mm, closing closed paths and
    /// extending along the initial edge(s) by <paramref name="overcutMm"/>.
    /// </summary>
    public static IReadOnlyList<PointMm> ApplyOvercut(CutPolyline polyline, double overcutMm)
    {
        ArgumentNullException.ThrowIfNull(polyline);

        if (polyline.Points.Count < 2)
            return polyline.Points.ToList();

        var result = new List<PointMm>(polyline.Points.Count + 2);
        result.AddRange(polyline.Points);

        if (!polyline.IsClosed)
            return result;

        // Ensure explicit closure back to the first vertex
        var start = polyline.Points[0];
        if (!result[^1].IsApproximatelyEqual(start, Epsilon))
        {
            result.Add(start);
        }

        if (overcutMm <= Epsilon)
            return result;

        // Walk forward from vertex 0 along the closed loop until remaining overcut distance is consumed
        double remaining = overcutMm;
        int segmentCount = result.Count - 1; // because result[^1] == result[0]

        for (int i = 0; i < segmentCount && remaining > Epsilon; i++)
        {
            var a = result[i];
            var b = result[i + 1];
            double segLen = a.DistanceTo(b);

            if (segLen <= Epsilon)
                continue;

            if (segLen >= remaining)
            {
                double t = remaining / segLen;
                var overcutEnd = new PointMm(
                    a.X + (b.X - a.X) * t,
                    a.Y + (b.Y - a.Y) * t);
                result.Add(overcutEnd);
                remaining = 0;
            }
            else
            {
                result.Add(b);
                remaining -= segLen;
            }
        }

        return result;
    }
}
