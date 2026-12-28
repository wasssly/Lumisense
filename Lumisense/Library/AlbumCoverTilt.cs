using System;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Media3D;

namespace Lumisense;

internal static class AlbumCoverTilt
{
    internal static double Angle(double position) => 4 * Math.Clamp(2 * position - 1, -1, 1);

    internal static double Follow(double current, double target, double seconds)
    {
        double next = target + (current - target) * Math.Exp(-seconds / 0.045);
        return Math.Abs(target - next) < 0.001 ? target : next;
    }

    internal static void Start(Grid host, ImageBrush cover)
    {
        if (host.ActualWidth <= 0 || host.Children.Count < 2 || host.Children[1] is not Border image ||
            (host.Children.Count > 2 && host.Children[2] is Viewport3D)) return;

        var pitch = new AxisAngleRotation3D(new Vector3D(1, 0, 0), 0);
        var yaw = new AxisAngleRotation3D(new Vector3D(0, 1, 0), 0);
        var rotation = new Transform3DGroup();
        rotation.Children.Add(new RotateTransform3D(pitch));
        rotation.Children.Add(new RotateTransform3D(yaw));
        var glare = new RadialGradientBrush(Color.FromArgb(26, 255, 255, 255), Color.FromArgb(0, 255, 255, 255))
        {
            Opacity = 0
        };

        // Прозрачный край оставляет сглаживание внутри текстуры, где его не обрежет граница 3D-сетки.
        double side = host.ActualWidth;
        double extent = (side + 4) / side;
        var surface = new Grid { Width = side + 4, Height = side + 4, Background = Brushes.Transparent };
        surface.Children.Add(new Border
        {
            Margin = new Thickness(2), CornerRadius = image.CornerRadius, Background = cover,
            Child = new Border { Background = glare, CornerRadius = image.CornerRadius }
        });
        RenderOptions.SetBitmapScalingMode(surface, BitmapScalingMode.HighQuality);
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
                Positions = new Point3DCollection
                {
                    new(-extent, extent, 0), new(-extent, -extent, 0),
                    new(extent, -extent, 0), new(extent, extent, 0)
                },
                TextureCoordinates = new PointCollection { new(0, 0), new(0, 1), new(1, 1), new(1, 0) },
                TriangleIndices = new Int32Collection { 0, 1, 2, 0, 2, 3 }
            },
            Transform = rotation,
            Material = material,
            CacheMode = new BitmapCache(2),
            Visual = surface
        });

        var center = new Point(0.5, 0.5);
        Point current = center, target = center;
        bool rendering = false, leaving = false;
        long lastFrame = 0;
        host.Children.Insert(2, viewport);
        host.Children[0].Opacity = host.Children[1].Opacity = 0;
        host.MouseMove += Move;
        host.MouseLeave += Leave;
        host.MouseEnter += Move;
        host.Unloaded += Unload;
        host.IsVisibleChanged += VisibilityChanged;
        host.SizeChanged += Resize;
        host.DataContextChanged += Recycle;
        Update(Mouse.GetPosition(host));

        void Move(object sender, MouseEventArgs e) => Update(e.GetPosition(host));

        void Update(Point point)
        {
            leaving = false;
            target = new Point(Math.Clamp(point.X / side, 0, 1), Math.Clamp(point.Y / side, 0, 1));
            StartRendering();
        }

        void Leave(object sender, MouseEventArgs e)
        {
            leaving = true;
            target = center;
            StartRendering();
        }

        void StartRendering()
        {
            if (rendering) return;
            rendering = true;
            lastFrame = Stopwatch.GetTimestamp();
            CompositionTarget.Rendering += Render;
        }

        void Render(object? sender, EventArgs e)
        {
            long now = Stopwatch.GetTimestamp();
            double elapsed = Stopwatch.GetElapsedTime(lastFrame, now).TotalSeconds;
            lastFrame = now;
            current = new Point(Follow(current.X, target.X, elapsed), Follow(current.Y, target.Y, elapsed));
            pitch.Angle = Angle(current.Y);
            yaw.Angle = Angle(current.X);
            glare.Center = glare.GradientOrigin = current;
            double opacity = leaving ? 0 : 1;
            glare.Opacity = Follow(glare.Opacity, opacity, elapsed);
            if (current != target || glare.Opacity != opacity) return;
            CompositionTarget.Rendering -= Render;
            rendering = false;
            if (leaving) Remove();
        }

        void Resize(object sender, SizeChangedEventArgs e)
        {
            if (host.ActualWidth != side) Remove();
        }

        void VisibilityChanged(object sender, DependencyPropertyChangedEventArgs e)
        {
            if (!host.IsVisible) Remove();
        }

        void Recycle(object sender, DependencyPropertyChangedEventArgs e) => Remove();
        void Unload(object sender, RoutedEventArgs e) => Remove();
        void Remove()
        {
            if (rendering) CompositionTarget.Rendering -= Render;
            host.MouseMove -= Move;
            host.MouseLeave -= Leave;
            host.MouseEnter -= Move;
            host.Unloaded -= Unload;
            host.IsVisibleChanged -= VisibilityChanged;
            host.SizeChanged -= Resize;
            host.DataContextChanged -= Recycle;
            host.Children.Remove(viewport);
            host.Children[0].Opacity = host.Children[1].Opacity = 1;
        }
    }
}
