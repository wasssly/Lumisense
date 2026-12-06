using System.Windows;
using System.Windows.Media;

namespace Lumisense;

// Контур со «сглаженными» углами: кривая начинается раньше, чем у обычного скругления, поэтому переход к прямой плавнее.
internal static class IslandOutline
{
    // Насколько кривая заходит на стороны по сравнению с радиусом; 1 даёт обычную дугу.
    private const double Reach = 1.45;

    // Доля захода кривой на стороне, на которой лежат её ручки, считая от вершины угла.
    private const double Handle = 0.42;

    // Контур «Notch Nook»: форма свисает с верхнего края экрана. Верхние углы прямые, а по бокам верхней стороны вогнутые «уши»
    // шириной ear уходят наружу от прямоугольника и сливаются с краем экрана, как вырез ноутбука. Скругляются только нижние углы.
    public static Geometry CreateNotch(Rect rect, double bottomRadius, double ear)
    {
        double r = Math.Clamp(bottomRadius, 0, Math.Min(rect.Width, rect.Height) / 2);
        // Ухо не должно заходить ниже начала нижнего скругления, пока форма ещё низкая (в начале раскрытия).
        double e = Math.Clamp(ear, 0, Math.Max(0, Math.Min(rect.Width / 2, rect.Height - r)));

        var geometry = new StreamGeometry();
        using (var g = geometry.Open())
        {
            g.BeginFigure(new Point(rect.Left - e, rect.Top), true, true);
            g.LineTo(new Point(rect.Right + e, rect.Top), true, false);
            // Правое ухо: четверть окружности с центром в (Right + e, Top + e), от верхней точки к левой.
            if (e > 0.01) g.ArcTo(new Point(rect.Right, rect.Top + e), new Size(e, e), 0, false, SweepDirection.Counterclockwise, true, false);
            g.LineTo(new Point(rect.Right, rect.Bottom - r), true, false);
            if (r > 0.01) g.ArcTo(new Point(rect.Right - r, rect.Bottom), new Size(r, r), 0, false, SweepDirection.Clockwise, true, false);
            g.LineTo(new Point(rect.Left + r, rect.Bottom), true, false);
            if (r > 0.01) g.ArcTo(new Point(rect.Left, rect.Bottom - r), new Size(r, r), 0, false, SweepDirection.Clockwise, true, false);
            g.LineTo(new Point(rect.Left, rect.Top + e), true, false);
            // Левое ухо: от правой точки окружности с центром в (Left - e, Top + e) к верхней.
            if (e > 0.01) g.ArcTo(new Point(rect.Left - e, rect.Top), new Size(e, e), 0, false, SweepDirection.Counterclockwise, true, false);
        }
        geometry.Freeze();
        return geometry;
    }

    // fromTopCenter: контур начинается с середины верхней стороны и идёт по часовой стрелке — от него считается полоса прогресса.
    // Каждый угол — одна кубическая кривая: её ручки лежат на сторонах на доле Handle захода k от самой вершины угла. Соединения сегментов
    // сглаженные, чтобы на стыках прямой и кривой обводка не получала излома.
    public static Geometry Create(Rect rect, double radius, bool fromTopCenter = false)
    {
        double room = Math.Min(rect.Width, rect.Height) / 2;
        double r = Math.Min(radius, room);
        if (r <= 0.01) return new RectangleGeometry(rect);

        double k = Math.Min(r * Reach, room), h = k * Handle;
        Point topLeft = rect.TopLeft, topRight = rect.TopRight, bottomRight = rect.BottomRight, bottomLeft = rect.BottomLeft;

        var geometry = new StreamGeometry();
        using (var g = geometry.Open())
        {
            g.BeginFigure(fromTopCenter ? new Point(rect.Left + rect.Width / 2, rect.Top) : Toward(topLeft, topRight, k), true, true);

            // Вершина угла, предыдущая и следующая вершины контура.
            foreach (var (apex, before, after) in new[] { (topRight, topLeft, bottomRight), (bottomRight, topRight, bottomLeft), (bottomLeft, bottomRight, topLeft), (topLeft, bottomLeft, topRight) })
            {
                g.LineTo(Toward(apex, before, k), true, true);
                g.BezierTo(Toward(apex, before, h), Toward(apex, after, h), Toward(apex, after, k), true, true);
            }
        }

        geometry.Freeze();
        return geometry;
    }

    // Точка на расстоянии distance от from в сторону to.
    private static Point Toward(Point from, Point to, double distance)
    {
        Vector direction = to - from;
        direction.Normalize();
        return from + direction * distance;
    }
}
