using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Rendering;
using Avalonia.Threading;

namespace STlauncher.App.Controls;

/// <summary>A short string of lights. Only the bulbs accept input, including after they break.</summary>
public sealed class WinterGarland : Control, ICustomHitTest
{
    public static readonly StyledProperty<bool> MotionEnabledProperty =
        AvaloniaProperty.Register<WinterGarland, bool>(nameof(MotionEnabled), true);

    public bool MotionEnabled
    {
        get => GetValue(MotionEnabledProperty);
        set => SetValue(MotionEnabledProperty, value);
    }

    private const int Count = 12;
    private const int RepairMs = 8000;
    private const int BurstMs = 420;
    private readonly long[] _repairAt = new long[Count];
    private readonly DispatcherTimer _timer = new();
    private int _hover = -1;
    private int _pressed = -1;
    private int _selected;

    private static readonly Pen Wire = new(new SolidColorBrush(Color.Parse("#BB493844")), 1.6);
    private static readonly Pen Filament = new(Brushes.Wheat, 1.25);
    private static readonly Pen Highlight = new(Brushes.Ivory, 1.5);
    private static readonly IBrush Socket = new SolidColorBrush(Color.Parse("#614952"));
    private static readonly Lamp[] Palette =
    {
        new(0xFFCA54), new(0x56EDDC), new(0xFF5275), new(0xFFC473), new(0xEF6AAC), new(0x88CFFF)
    };

    private sealed class Lamp
    {
        public IBrush Glass { get; }
        public IBrush Halo { get; }

        public Lamp(uint rgb)
        {
            Glass = new SolidColorBrush(Color.FromUInt32(0xFF000000 | rgb));
            Halo = new RadialGradientBrush
            {
                GradientStops =
                {
                    new GradientStop(Color.FromUInt32(0xAB000000 | rgb), 0),
                    new GradientStop(Color.FromUInt32(0x44000000 | rgb), 0.45),
                    new GradientStop(Color.FromUInt32(rgb), 1)
                }
            };
        }
    }

    static WinterGarland()
    {
        AffectsRender<WinterGarland>(IsFocusedProperty);
    }

    public WinterGarland()
    {
        Cursor = new Cursor(StandardCursorType.Hand);
        Focusable = true;
        _timer.Tick += (_, _) => Refresh();
        DetachedFromVisualTree += (_, _) => Reset();
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == IsVisibleProperty && !IsVisible)
        {
            Reset();
        }
        else if (change.Property == MotionEnabledProperty)
        {
            Refresh();
        }
    }

    private void Reset()
    {
        _timer.Stop();
        Array.Clear(_repairAt);
        _hover = _pressed = -1;
        InvalidateVisual();
    }

    // Two parabolic loops with the same coordinates for drawing and picking.
    private Point WirePoint(double t)
    {
        var u = t * 2 % 1;
        return new Point(Bounds.Width * t, 1 + (Bounds.Height - 15) * 4 * u * (1 - u));
    }

    private Point Centre(int i) => WirePoint((i + 0.5) / Count) + new Vector(0, 7);

    private int BulbAt(Point point)
    {
        if (point.X < 0 || point.X >= Bounds.Width || point.Y < 0 || point.Y >= Bounds.Height)
        {
            return -1;
        }

        var index = (int)(point.X * Count / Bounds.Width);
        var delta = point - Centre(index);
        return Math.Abs(delta.X) <= 11 && Math.Abs(delta.Y) <= 12 ? index : -1;
    }

    bool ICustomHitTest.HitTest(Point point) => BulbAt(point) >= 0;

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        var over = BulbAt(e.GetPosition(this));
        if (over != _hover)
        {
            _hover = over;
            InvalidateVisual();
        }
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        _hover = -1;
        InvalidateVisual();
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            return;
        }

        _pressed = BulbAt(e.GetPosition(this));
        if (_pressed >= 0)
        {
            _selected = _pressed;
            e.Pointer.Capture(this);
            e.Handled = true;
        }
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        _pressed = -1;
        base.OnPointerCaptureLost(e);
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (_pressed < 0 || e.InitialPressMouseButton != MouseButton.Left)
        {
            return;
        }

        if (_pressed == BulbAt(e.GetPosition(this)))
        {
            Toggle(_pressed);
        }
        _pressed = -1;
        e.Pointer.Capture(null);
        e.Handled = true;
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        switch (e.Key)
        {
            case Key.Left:
            case Key.Right:
                _selected = (_selected + (e.Key == Key.Left ? -1 : 1) + Count) % Count;
                InvalidateVisual();
                break;
            case Key.Enter:
            case Key.Space:
                Toggle(_selected);
                break;
            default:
                return;
        }
        e.Handled = true;
    }

    private void Toggle(int index)
    {
        var now = Environment.TickCount64;
        _repairAt[index] = _repairAt[index] > now ? 0 : now + RepairMs;
        Refresh();
    }

    // Sleep until the earliest repair once the last burst has settled. No idle ticks.
    private void Refresh()
    {
        _timer.Stop();
        var now = Environment.TickCount64;
        var delay = long.MaxValue;
        var animate = MotionEnabled && FrameClock.Of(this) == FrameClock.Watching.InFront;
        for (var i = 0; i < Count; i++)
        {
            var remaining = _repairAt[i] - now;
            if (remaining <= 0)
            {
                _repairAt[i] = 0;
                continue;
            }

            var bursting = animate && remaining > RepairMs - BurstMs;
            delay = Math.Min(delay, bursting ? 25 : remaining);
        }

        if (delay != long.MaxValue)
        {
            _timer.Interval = TimeSpan.FromMilliseconds(delay);
            _timer.Start();
        }
        InvalidateVisual();
    }

    public override void Render(DrawingContext context)
    {
        var now = Environment.TickCount64;
        var last = WirePoint(0);
        for (var i = 1; i <= Count * 2; i++)
        {
            var next = WirePoint((double)i / (Count * 2));
            context.DrawLine(Wire, last, next);
            last = next;
        }

        for (var i = 0; i < Count; i++)
        {
            var p = Centre(i);
            var lamp = Palette[i % Palette.Length];
            var hot = _hover == i || (_hover < 0 && IsFocused && _selected == i);
            var remaining = _repairAt[i] - now;
            if (remaining <= 0)
            {
                var radius = hot ? 22 : 16;
                context.DrawEllipse(lamp.Halo, null, p, radius, radius);
            }

            context.FillRectangle(Socket, new Rect(p.X - 3, p.Y - 8, 6, 5), 1);
            context.DrawLine(Filament, p + new Vector(-2, -6), p + new Vector(2, -6));
            if (remaining <= 0)
            {
                var width = hot ? 9 : 7;
                context.FillRectangle(lamp.Glass, new Rect(p.X - width / 2.0, p.Y - 4, width, width + 3), width / 2f);
                context.DrawLine(Highlight, p + new Vector(-1, -1), p + new Vector(-1, 3));
            }
            else
            {
                // The socket and broken filament stay on the wire.
                context.DrawLine(Filament, p + new Vector(-2, -3), p + new Vector(-1, 1));
                context.DrawLine(Filament, p + new Vector(2, -3), p + new Vector(1, -1));
                if (hot)
                {
                    context.DrawEllipse(null, Filament, p, 8, 8);
                }
                if (MotionEnabled && remaining > RepairMs - BurstMs && FrameClock.Of(this) == FrameClock.Watching.InFront)
                {
                    DrawBurst(context, lamp, p, (RepairMs - remaining) / (double)BurstMs);
                }
            }
        }
    }

    private static void DrawBurst(DrawingContext context, Lamp lamp, Point p, double t)
    {
        using var fade = context.PushOpacity(1 - t * t);
        if (t < 0.45)
        {
            var radius = 22 * (1 - t / 0.45);
            context.DrawEllipse(lamp.Halo, null, p, radius, radius);
        }
        for (var j = 0; j < 9; j++)
        {
            var (sin, cos) = Math.SinCos(j * Math.Tau / 9);
            var radius = (j % 2 == 0 ? 32 : 23) * t + 3;
            var centre = p + new Vector(cos * radius, sin * radius + 37 * t * t);
            using var turn = context.PushTransform(Matrix.CreateRotation(j + 6 * t, centre));
            context.FillRectangle(j % 3 == 0 ? Brushes.Ivory : lamp.Glass,
                new Rect(centre.X - 1.5, centre.Y - 2, 3, 5));
        }
    }
}
