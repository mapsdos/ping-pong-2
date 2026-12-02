using System.Collections.Generic;
using UnityEngine;

/// <summary>
/// Recognizes roughly circular strokes drawn on a surface.
/// </summary>
public class CircleRecognizer : MonoBehaviour
{
    [Header("Configuracion")]
    public float maxClosureRatio = 0.20f;
    public float maxRadiusError = 0.15f;
    public int minPoints = 20;

    public bool IsCircle(
        List<Vector3> points,
        Vector3 surfaceNormal,
        out Vector3 center,
        out float radius)
    {
        return IsCircle(points, surfaceNormal, out center, out radius, out _);
    }

    public bool IsCircle(
        List<Vector3> points,
        Vector3 surfaceNormal,
        out Vector3 center,
        out float radius,
        out Vector3 usedNormal)
    {
        center = Vector3.zero;
        radius = 0f;
        usedNormal = Vector3.zero;

        if (points == null || points.Count < minPoints)
            return false;

        float strokeLength = 0f;
        for (int i = 1; i < points.Count; i++)
            strokeLength += Vector3.Distance(points[i - 1], points[i]);

        float closureDistance = Vector3.Distance(points[0], points[points.Count - 1]);
        if (strokeLength <= 0f || closureDistance > strokeLength * maxClosureRatio)
            return false;

        Vector3 estimated = EstimateNormal(points);
        Vector3 normal = surfaceNormal.sqrMagnitude > 1e-6f
            ? surfaceNormal.normalized
            : estimated;

        // Prefer stroke-estimated normal if it roughly agrees with the surface.
        if (estimated.sqrMagnitude > 1e-6f &&
            surfaceNormal.sqrMagnitude > 1e-6f &&
            Vector3.Dot(estimated, surfaceNormal.normalized) < 0f)
        {
            estimated = -estimated;
        }
        if (estimated.sqrMagnitude > 1e-6f)
            normal = estimated;

        if (normal.sqrMagnitude < 1e-6f)
            return false;

        usedNormal = normal;

        Vector3 axisX = Vector3.Cross(normal, Vector3.up);
        if (axisX.sqrMagnitude < 0.001f)
            axisX = Vector3.Cross(normal, Vector3.right);
        axisX.Normalize();
        Vector3 axisY = Vector3.Cross(normal, axisX).normalized;

        Vector2 centroid = Vector2.zero;
        var projected = new List<Vector2>(points.Count);

        // Project relative to average point for a more stable center.
        Vector3 origin = Vector3.zero;
        foreach (Vector3 point in points)
            origin += point;
        origin /= points.Count;

        foreach (Vector3 point in points)
        {
            Vector3 relative = point - origin;
            Vector2 p = new Vector2(
                Vector3.Dot(relative, axisX),
                Vector3.Dot(relative, axisY));
            projected.Add(p);
            centroid += p;
        }

        centroid /= projected.Count;

        foreach (Vector2 p in projected)
            radius += Vector2.Distance(p, centroid);
        radius /= projected.Count;

        if (radius < 0.01f)
            return false;

        float squaredError = 0f;
        foreach (Vector2 p in projected)
        {
            float distance = Vector2.Distance(p, centroid);
            float error = distance - radius;
            squaredError += error * error;
        }

        float rmsError = Mathf.Sqrt(squaredError / projected.Count);
        if (rmsError / radius > maxRadiusError)
            return false;

        // Center in the stroke plane (average plane of the circle).
        center = origin + axisX * centroid.x + axisY * centroid.y;
        return true;
    }

    static Vector3 EstimateNormal(List<Vector3> points)
    {
        // Newell's method on the polyline (closed with first point).
        Vector3 normal = Vector3.zero;
        for (int i = 0; i < points.Count; i++)
        {
            Vector3 current = points[i];
            Vector3 next = points[(i + 1) % points.Count];
            normal.x += (current.y - next.y) * (current.z + next.z);
            normal.y += (current.z - next.z) * (current.x + next.x);
            normal.z += (current.x - next.x) * (current.y + next.y);
        }
        return normal.normalized;
    }
}
