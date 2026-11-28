using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Lumisense;

// Фон «Mesh-градиент» (как в Apple Music): сетка 4×4 цветов обложки с бикубической интерполяцией (Catmull-Rom),
// поверхность медленно «колышется» двумя низкочастотными волнами. Поле считается в маленький битмап, растянутый на окно,
// поэтому BlurEffect не нужен; движение идёт от общего таймера (AmbientMotionTimer_Tick) и стоит на паузе.
public partial class NowPlayingWindow
{
    private const int MeshColumns = 4;
    private const int MeshRows = 4;
    private const int MeshBitmapWidth = 96;
    private const double MeshColorBlendPerSecond = 3.0;
    private const float MeshBrightness = 0.86f;
    private const float MeshSaturation = 1.25f;
    private const float MeshMotionScale = 1.5f;
    private const float MeshWarpMain = 0.085f;
    private const float MeshWarpSecondary = 0.045f;
    private const float TwoPi = 6.2831855f;

    private readonly float[] _meshColors = new float[MeshRows * MeshColumns * 3];
    private readonly float[] _meshTargets = new float[MeshRows * MeshColumns * 3];
    private WriteableBitmap? _meshBitmap;
    private byte[] _meshPixels = Array.Empty<byte>();
    private int _meshHeight;
    private bool _meshHasPalette;

    // Целевые цвета узлов: цвета обложки раскладываются по сетке шагом золотого сечения, чтобы соседние узлы различались,
    // а доля узлов у цвета была пропорциональна его площади на обложке.
    private void SetMeshPalette(PalettePoint[] clusters, bool instant)
    {
        if (clusters.Length == 0) return;

        double totalWeight = clusters.Sum(cluster => cluster.Weight);
        if (totalWeight <= 0) return;

        for (int row = 0; row < MeshRows; row++)
        {
            for (int column = 0; column < MeshColumns; column++)
            {
                int cell = row * MeshColumns + column;
                double position = (0.5 + cell * 0.6180339887) % 1.0 * totalWeight;
                PalettePoint cluster = clusters[^1];
                double accumulated = 0;
                foreach (PalettePoint candidate in clusters)
                {
                    accumulated += candidate.Weight;
                    if (position <= accumulated)
                    {
                        cluster = candidate;
                        break;
                    }
                }

                double shade = 0.78 + 0.30 * ((column * 5 + row * 7) % 4) / 3.0;
                int offset = cell * 3;
                _meshTargets[offset] = (float)Math.Min(255, cluster.Red * shade);
                _meshTargets[offset + 1] = (float)Math.Min(255, cluster.Green * shade);
                _meshTargets[offset + 2] = (float)Math.Min(255, cluster.Blue * shade);
            }
        }

        if (instant || !_meshHasPalette) Array.Copy(_meshTargets, _meshColors, _meshTargets.Length);
        _meshHasPalette = true;
        if (instant) RenderMeshFrame(0);
    }

    // Размер битмапа подгоняется под пропорции окна; вызывается при смене размера и при включении фона.
    private void UpdateMeshBitmap()
    {
        double width = ActualWidth, height = ActualHeight;
        if (width <= 0 || height <= 0) return;

        int bitmapHeight = Math.Max(32, (int)Math.Round(MeshBitmapWidth * height / width));
        if (_meshBitmap is null || bitmapHeight != _meshHeight)
        {
            _meshHeight = bitmapHeight;
            _meshBitmap = new WriteableBitmap(MeshBitmapWidth, bitmapHeight, 96, 96, PixelFormats.Pbgra32, null);
            _meshPixels = new byte[MeshBitmapWidth * bitmapHeight * 4];
            MeshBackdrop.Source = _meshBitmap;
        }

        RenderMeshFrame(0);
    }

    private static float CatmullRom(float p0, float p1, float p2, float p3, float t) =>
        0.5f * (2f * p1 + (-p0 + p2) * t + (2f * p0 - 5f * p1 + 4f * p2 - p3) * t * t + (-p0 + 3f * p1 - 3f * p2 + p3) * t * t * t);

    // Один кадр. dt — секунды с прошлого кадра для плавного перетекания цветов; dt = 0 сразу ставит целевые цвета.
    private void RenderMeshFrame(double dt)
    {
        if (_meshBitmap is null || MeshBackdrop.Visibility != Visibility.Visible || ActualHeight <= 0) return;

        float blend = dt <= 0 ? 1f : (float)(1 - Math.Exp(-dt * MeshColorBlendPerSecond));
        for (int index = 0; index < _meshColors.Length; index++)
            _meshColors[index] += (_meshTargets[index] - _meshColors[index]) * blend;

        float time = (float)_ambientMotionTime * MeshMotionScale;
        int width = MeshBitmapWidth;
        int height = _meshHeight;
        byte[] pixels = _meshPixels;
        Span<float> rowValues = stackalloc float[4];
        Span<float> channels = stackalloc float[3];
        int offset = 0;
        for (int y = 0; y < height; y++)
        {
            float v = (y + 0.5f) / height;
            for (int x = 0; x < width; x++)
            {
                float u = (x + 0.5f) / width;
                float warpedU = u + MeshWarpMain * MathF.Sin(TwoPi * 0.9f * v + time * 0.33f)
                                  + MeshWarpSecondary * MathF.Sin(TwoPi * 0.6f * (u + v) - time * 0.27f);
                float warpedV = v + MeshWarpMain * MathF.Sin(TwoPi * 0.8f * u - time * 0.29f)
                                  + MeshWarpSecondary * MathF.Cos(TwoPi * 0.7f * (u - v) + time * 0.23f);

                float gridX = Math.Clamp(warpedU, 0f, 1f) * (MeshColumns - 1);
                float gridY = Math.Clamp(warpedV, 0f, 1f) * (MeshRows - 1);
                int cellX = Math.Min((int)gridX, MeshColumns - 2);
                int cellY = Math.Min((int)gridY, MeshRows - 2);
                float fractionX = gridX - cellX;
                float fractionY = gridY - cellY;

                for (int channel = 0; channel < 3; channel++)
                {
                    for (int rowOffset = -1; rowOffset <= 2; rowOffset++)
                    {
                        int row = Math.Clamp(cellY + rowOffset, 0, MeshRows - 1) * MeshColumns;
                        rowValues[rowOffset + 1] = CatmullRom(
                            _meshColors[(row + Math.Clamp(cellX - 1, 0, MeshColumns - 1)) * 3 + channel],
                            _meshColors[(row + cellX) * 3 + channel],
                            _meshColors[(row + cellX + 1) * 3 + channel],
                            _meshColors[(row + Math.Clamp(cellX + 2, 0, MeshColumns - 1)) * 3 + channel],
                            fractionX);
                    }

                    channels[channel] = CatmullRom(rowValues[0], rowValues[1], rowValues[2], rowValues[3], fractionY);
                }

                // Смесь цветов тускнеет, поэтому насыщенность возвращается; яркость чуть снижена, чтобы текст поверх фона читался.
                float luminance = 0.299f * channels[0] + 0.587f * channels[1] + 0.114f * channels[2];
                pixels[offset++] = ToByte((luminance + (channels[2] - luminance) * MeshSaturation) * MeshBrightness);
                pixels[offset++] = ToByte((luminance + (channels[1] - luminance) * MeshSaturation) * MeshBrightness);
                pixels[offset++] = ToByte((luminance + (channels[0] - luminance) * MeshSaturation) * MeshBrightness);
                pixels[offset++] = 255;
            }
        }

        _meshBitmap.WritePixels(new Int32Rect(0, 0, width, height), pixels, width * 4, 0);
    }
}
