using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;

namespace EndoraReplay.App.Output;

/// <summary>The animated REPLAY badge: a spinning ring and a word that turns over every few seconds, in the title-safe corner.</summary>
public static class ReplayBadgeVisual
{
    public static FrameworkElement Create(string text, int outputHeight)
    {
        var scale = outputHeight / 1080.0;
        var ringSize = 46 * scale;
        var ring = new Grid { Width = ringSize, Height = ringSize, Margin = new Thickness(0, 0, 14 * scale, 0), VerticalAlignment = VerticalAlignment.Center };
        var arc = new Ellipse
        {
            Stroke = new LinearGradientBrush(Color.FromRgb(0xFF, 0x3B, 0x3B), Color.FromRgb(0xFF, 0xB0, 0x20), 0),
            StrokeThickness = 6 * scale,
            StrokeDashArray = [5, 2.2],
            StrokeDashCap = PenLineCap.Round,
        };
        var spin = new RotateTransform();
        arc.RenderTransform = spin;
        arc.RenderTransformOrigin = new Point(0.5, 0.5);
        ring.Children.Add(arc);
        ring.Children.Add(new Path
        {
            Data = Geometry.Parse("M0,0 L0,12 L10,6 Z"), Fill = Brushes.White, Stretch = Stretch.Uniform,
            Width = ringSize * 0.34, Height = ringSize * 0.34, Margin = new Thickness(ringSize * 0.06, 0, 0, 0),
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
        });

        var word = new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(text) ? "REPLAY" : text.ToUpperInvariant(),
            Foreground = Brushes.White, FontSize = 40 * scale, FontWeight = FontWeights.Black,
            FontFamily = new FontFamily("Segoe UI"), VerticalAlignment = VerticalAlignment.Center,
        };
        var turn = new ScaleTransform(1, 1);
        word.RenderTransform = turn;
        word.RenderTransformOrigin = new Point(0.5, 0.5);

        var panel = new StackPanel { Orientation = Orientation.Horizontal };
        panel.Children.Add(ring);
        panel.Children.Add(word);
        var badge = new Border
        {
            Child = panel,
            Padding = new Thickness(18 * scale, 10 * scale, 26 * scale, 10 * scale),
            CornerRadius = new CornerRadius(40 * scale),
            Background = new SolidColorBrush(Color.FromArgb(0xCC, 0x10, 0x12, 0x16)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(0x99, 0xFF, 0x3B, 0x3B)),
            BorderThickness = new Thickness(2 * scale),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Bottom,
            // Inside the 5% title-safe area.
            Margin = new Thickness(0, 0, 96 * scale, 54 * scale),
        };

        spin.BeginAnimation(RotateTransform.AngleProperty,
            new DoubleAnimation(0, 360, TimeSpan.FromSeconds(1.6)) { RepeatBehavior = RepeatBehavior.Forever });
        var flip = new DoubleAnimationUsingKeyFrames { RepeatBehavior = RepeatBehavior.Forever, Duration = TimeSpan.FromSeconds(3.5) };
        var ease = new SineEase { EasingMode = EasingMode.EaseInOut };
        flip.KeyFrames.Add(new DiscreteDoubleKeyFrame(1, KeyTime.FromTimeSpan(TimeSpan.Zero)));
        flip.KeyFrames.Add(new LinearDoubleKeyFrame(1, KeyTime.FromTimeSpan(TimeSpan.FromSeconds(2.9))));
        flip.KeyFrames.Add(new EasingDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.FromSeconds(3.2)), ease));
        flip.KeyFrames.Add(new EasingDoubleKeyFrame(1, KeyTime.FromTimeSpan(TimeSpan.FromSeconds(3.5)), ease));
        turn.BeginAnimation(ScaleTransform.ScaleXProperty, flip);
        return badge;
    }
}
