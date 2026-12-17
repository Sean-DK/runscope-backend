using System.Text.Json;
using RunScope.Core.Models;

namespace RunScope.Api.Features.Routes;

// The server's copy of the app's routeGeometry.ts, for runs whose positions
// come from a tracker rather than the phone. Kept in step with it, so a
// tracker run is measured the same way a phone run is.
public sealed class RouteGeometry
{
    private const double EarthRadius = 6371000;

    public IReadOnlyList<(double Lng, double Lat)> Coordinates { get; }

    // Distance along the course to each coordinate
    private readonly double[] _cumulative;

    public double Length => _cumulative.Length > 0 ? _cumulative[^1] : 0;

    private RouteGeometry(List<(double Lng, double Lat)> coordinates)
    {
        Coordinates = coordinates;
        _cumulative = new double[coordinates.Count];
        for (var i = 1; i < coordinates.Count; i++)
            _cumulative[i] = _cumulative[i - 1] + Haversine(coordinates[i - 1], coordinates[i]);
    }

    // getOrderedRouteCoordinates: each pair of waypoints' segment in order,
    // without repeating the point where one segment meets the next
    public static RouteGeometry For(Core.Models.Route route)
    {
        var waypoints = route.Waypoints.OrderBy(w => w.Order).ToList();
        var coords = new List<(double, double)>();
        for (var i = 0; i < waypoints.Count - 1; i++)
        {
            var segment = route.Segments.FirstOrDefault(s =>
                s.FromWaypointId == waypoints[i].Id && s.ToWaypointId == waypoints[i + 1].Id);
            if (segment is null) continue;
            var path = JsonSerializer.Deserialize<double[][]>(segment.PathJson) ?? [];
            foreach (var p in coords.Count == 0 ? path : path.Skip(1))
                if (p.Length >= 2) coords.Add((p[0], p[1]));
        }
        return new RouteGeometry(coords);
    }

    // projectDistanceAlongRoute: how far along the course a position is,
    // looking only near where the runner last was so a course that doubles
    // back on itself can't jump them ahead or behind
    public double Project((double Lng, double Lat) position, double lastDistance, double searchWindow = 1000)
    {
        var coords = Coordinates;
        if (coords.Count < 2) return 0;

        var windowStart = Math.Max(0, lastDistance - searchWindow);
        var windowEnd = Math.Min(Length, lastDistance + searchWindow);

        var startSegment = 0;
        var endSegment = coords.Count - 2;
        for (var i = 0; i < _cumulative.Length - 1; i++)
            if (_cumulative[i + 1] >= windowStart) { startSegment = i; break; }
        for (var i = coords.Count - 2; i >= 0; i--)
            if (_cumulative[i] <= windowEnd) { endSegment = i; break; }

        var bestDist = double.PositiveInfinity;
        var bestSegment = startSegment;
        var bestT = 0.0;
        for (var i = startSegment; i <= endSegment; i++)
        {
            var t = ClosestFraction(position, coords[i], coords[i + 1]);
            var dist = Haversine(position, Lerp(coords[i], coords[i + 1], t));
            if (dist < bestDist)
            {
                bestDist = dist;
                bestSegment = i;
                bestT = t;
            }
        }

        var segStart = coords[bestSegment];
        return _cumulative[bestSegment] + Haversine(segStart, Lerp(segStart, coords[bestSegment + 1], bestT));
    }

    // Where along a→b (0 to 1) it comes closest to p, treating lng/lat as flat
    // like the app does: fine over a few hundred meters
    public static double ClosestFraction((double Lng, double Lat) p, (double Lng, double Lat) a, (double Lng, double Lat) b)
    {
        var dx = b.Lng - a.Lng;
        var dy = b.Lat - a.Lat;
        var lenSq = dx * dx + dy * dy;
        if (lenSq == 0) return 0;
        var t = ((p.Lng - a.Lng) * dx + (p.Lat - a.Lat) * dy) / lenSq;
        return Math.Clamp(t, 0, 1);
    }

    public static (double Lng, double Lat) Lerp((double Lng, double Lat) a, (double Lng, double Lat) b, double t) =>
        (a.Lng + t * (b.Lng - a.Lng), a.Lat + t * (b.Lat - a.Lat));

    public static double Haversine((double Lng, double Lat) a, (double Lng, double Lat) b)
    {
        static double Rad(double d) => d * Math.PI / 180;
        var dLat = Rad(b.Lat - a.Lat);
        var dLng = Rad(b.Lng - a.Lng);
        var h = Math.Pow(Math.Sin(dLat / 2), 2) +
                Math.Cos(Rad(a.Lat)) * Math.Cos(Rad(b.Lat)) * Math.Pow(Math.Sin(dLng / 2), 2);
        return EarthRadius * 2 * Math.Atan2(Math.Sqrt(h), Math.Sqrt(1 - h));
    }
}
