using Avalonia;
using Avalonia.Media;

namespace FatzMedia.Motion.Avalonia;

/// <summary>Where an animation goes inside its control: the same rules as Avalonia's <c>Image</c>, centred.</summary>
static class MotionLayout
{
    /// <summary>The rectangle the animation is drawn into (it may be larger than the control for <see cref="Stretch.UniformToFill"/>).</summary>
    public static Rect Target(Stretch stretch, Size control, Size animation)
    {
        if (animation.Width <= 0 || animation.Height <= 0)
            return default;

        var scale = stretch.CalculateScaling(control, animation, StretchDirection.Both);
        var size = new Size(animation.Width * scale.X, animation.Height * scale.Y);
        return new Rect((control.Width - size.Width) / 2, (control.Height - size.Height) / 2, size.Width, size.Height);
    }

    /// <summary>The size the control asks for: the animation's own size, fitted to the space as <paramref name="stretch"/> says.</summary>
    public static Size Measure(Stretch stretch, Size available, Size animation) =>
        animation.Width <= 0 || animation.Height <= 0 ? default : stretch.CalculateSize(available, animation, StretchDirection.Both);
}
