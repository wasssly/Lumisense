using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Media3D;

namespace Lumisense;

internal static class AlbumCoverTilt
{
    internal static double Angle(double position) => 4 * Math.Clamp(2 * position - 1, -1, 1);

    internal static void Start(Grid host, ImageBrush cover)
    {
        if (host.Children[2] is Viewport3D || host.ActualWidth <= 0) return;

        var pitch = new AxisAngleRotation3D(new Vector3D(1, 0, 0), 0);
        var yaw = new AxisAngleRotation3D(new Vector3D(0, 1, 0), 0);
        var rotation = new Transform3DGroup();
        rotation.Children.Add(new RotateTransform3D(pitch));
        rotation.Children.Add(new RotateTransform3D(yaw));
        var glare = new RadialGradientBrush(Color.FromArgb(48, 255, 255, 255), Colors.Transparent);
        var material = new DiffuseMaterial();
        Viewport2DVisual3D.SetIsVisualHostMaterial(material, true);
        var viewport = new Viewport3D
        {
            IsHitTestVisible = false,
            ClipToBounds = false,
            Camera = new PerspectiveCamera(new Point3D(0, 0, 4), new Vector3D(0, 0, -1),
                new Vector3D(0, 1, 0), 2 * Math.Atan(0.25) * 180 / Math.PI)
        };
        viewport.Children.Add(new ModelVisual3D { Content = new AmbientLight(Colors.White) });
        viewport.Children.Add(new Viewport2DVisual3D
        {
            Geometry = new MeshGeometry3D
            {
                Positions = new Point3DCollection { new(-1, 1, 0), new(-1, -1, 0), new(1, -1, 0), new(1, 1, 0) },
                TextureCoordinates = new PointCollection { new(0, 0), new(0, 1), new(1, 1), new(1, 0) },
                TriangleIndices = new Int32Collection { 0, 1, 2, 0, 2, 3 }
            },
            Transform = rotation,
            Material = material,
            Visual = new Border
            {
                Width = host.ActualWidth, Height = host.ActualWidth,
                CornerRadius = new CornerRadius(6), Background = cover,
                Child = new Border { Background = glare, CornerRadius = new CornerRadius(6) }
            }
        });

        // Значок воспроизведения и кнопка остаются в плоскости списка.
        host.Children.Insert(2, viewport);
        host.Children[0].Opacity = host.Children[1].Opacity = 0;
        host.MouseMove += Move;
        host.MouseLeave += Leave;
        host.MouseEnter += Move;
        host.Unloaded += Unload;
        host.DataContextChanged += Recycle;
        Update(Mouse.GetPosition(host));

        void Move(object sender, MouseEventArgs e) => Update(e.GetPosition(host));

        void Update(Point point)
        {
            if (host.ActualWidth <= 0) return;
            var p = new Point(point.X / host.ActualWidth, point.Y / host.ActualWidth);
            glare.Center = glare.GradientOrigin = p;
            glare.BeginAnimation(Brush.OpacityProperty, new DoubleAnimation(1, TimeSpan.FromMilliseconds(90)));
            Rotate(pitch, Angle(p.Y), 100);
            Rotate(yaw, Angle(p.X), 100);
        }

        void Leave(object sender, MouseEventArgs e)
        {
            Rotate(pitch, 0, 220);
            Rotate(yaw, 0, 220);
            var fade = new DoubleAnimation(0, TimeSpan.FromMilliseconds(220));
            fade.Completed += (_, _) => { if (!host.IsMouseOver) Remove(); };
            glare.BeginAnimation(Brush.OpacityProperty, fade);
        }

        void Recycle(object sender, DependencyPropertyChangedEventArgs e) => Remove();
        void Unload(object sender, RoutedEventArgs e) => Remove();
        void Remove()
        {
            if (!host.Children.Contains(viewport)) return;
            host.MouseMove -= Move;
            host.MouseLeave -= Leave;
            host.MouseEnter -= Move;
            host.Unloaded -= Unload;
            host.DataContextChanged -= Recycle;
            host.Children.Remove(viewport);
            host.Children[0].Opacity = host.Children[1].Opacity = 1;
        }
    }

    private static void Rotate(AxisAngleRotation3D rotation, double angle, int ms) =>
        rotation.BeginAnimation(AxisAngleRotation3D.AngleProperty, new DoubleAnimation(rotation.Angle, angle, TimeSpan.FromMilliseconds(ms))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        });
}
