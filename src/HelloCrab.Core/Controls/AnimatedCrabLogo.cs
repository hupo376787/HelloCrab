using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;

namespace HelloCrab.Core.Controls;

public enum CrabMotion { Idle, Pinch, Spin, Jump }

/// <summary>沿用应用 Logo 的轮廓和配色，独立绘制钳子以支持开合。</summary>
public sealed class AnimatedCrabLogo : Control
{
    private static readonly IBrush Coral = new SolidColorBrush(Color.Parse("#FF6B70"));
    private static readonly IBrush DarkCoral = new SolidColorBrush(Color.Parse("#E9474C"));
    private static readonly IBrush Face = new SolidColorBrush(Color.Parse("#355A53"));
    private static readonly Pen SmilePen = new(Face, 14, lineCap: PenLineCap.Round);
    private static readonly Geometry Body = Geometry.Parse(
        "M256,168 C350,163 426,223 438,302 C434,369 352,415 256,415 C159,415 79,370 74,305 C79,229 156,168 256,168 Z");
    private static readonly Geometry Arm = Geometry.Parse(
        "M28,162 C25,205 53,246 88,270 L115,237 C84,214 65,191 62,160 Z");
    private static readonly Geometry BackClaw = Geometry.Parse(
        "M43,175 C95,182 158,155 164,96 C170,71 150,81 107,86 L48,112 Z");
    private static readonly Geometry FrontClaw = Geometry.Parse(
        "M118,5 C57,6 0,50 0,113 C-2,148 14,175 44,176 C76,178 104,139 107,100 C109,60 102,36 126,14 Q132,3 118,5 Z");
    private static readonly Geometry OuterLeg = Geometry.Parse(
        "M78,306 C26,317 -6,351 1,391 Q4,410 15,406 Q21,403 20,389 C21,360 48,345 91,340 Z");
    private static readonly Geometry MiddleLeg = Geometry.Parse(
        "M109,356 C52,380 33,421 58,469 Q68,482 74,470 C77,466 67,447 72,427 C77,407 99,396 140,385 Z");
    private static readonly Geometry InnerLeg = Geometry.Parse(
        "M173,391 C134,422 121,467 151,503 Q160,512 167,504 C170,500 157,480 159,463 C161,440 181,423 201,411 Z");
    private static readonly Geometry Eye = Geometry.Parse(
        "M181,216 C186,216 189,221 189,225 L189,237 C189,248 173,248 173,237 L173,225 C173,220 176,216 181,216 Z");
    private static readonly Geometry Smile = Geometry.Parse("M237,236 Q256,255 275,236");
    private static readonly Matrix Mirror = new(-1, 0, 0, 1, 512, 0);

    private readonly DispatcherTimer _timer;
    private readonly long _createdAt = Stopwatch.GetTimestamp();
    private long _motionStartedAt;
    private long _nextMotionAt;
    private bool _attached;
    private bool _autoAnimate = true;
    private CrabMotion _motion;

    public AnimatedCrabLogo()
    {
        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(33) };
        _timer.Tick += Tick;
        ScheduleNextMotion();
    }

    public bool AutoAnimate
    {
        get => _autoAnimate;
        set
        {
            _autoAnimate = value;
            Rest();
        }
    }

    public void Play(CrabMotion motion)
    {
        _motion = motion;
        _motionStartedAt = Stopwatch.GetTimestamp();
        if (_attached)
            _timer.Start();
        InvalidateVisual();
    }

    public void Rest()
    {
        _motion = CrabMotion.Idle;
        ScheduleNextMotion();
        if (_autoAnimate && _attached)
            _timer.Start();
        else
            _timer.Stop();
        InvalidateVisual();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _attached = true;
        Rest();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _attached = false;
        _timer.Stop();
        base.OnDetachedFromVisualTree(e);
    }

    private static double Duration(CrabMotion motion) => motion switch
    {
        CrabMotion.Pinch => 1.2,
        CrabMotion.Spin => 1.4,
        CrabMotion.Jump => 0.9,
        _ => 0
    };

    private void ScheduleNextMotion()
        => _nextMotionAt = Environment.TickCount64 + Random.Shared.Next(4000, 8001);

    private void Tick(object? sender, EventArgs e)
    {
        if (_motion != CrabMotion.Idle
            && Stopwatch.GetElapsedTime(_motionStartedAt).TotalSeconds >= Duration(_motion))
            Rest();
        else if (_motion == CrabMotion.Idle && _autoAnimate && Environment.TickCount64 >= _nextMotionAt)
            Play((CrabMotion)Random.Shared.Next(1, 4));
        InvalidateVisual();
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        var elapsed = Stopwatch.GetElapsedTime(_createdAt).TotalSeconds;
        var progress = _motion == CrabMotion.Idle ? 0
            : Math.Clamp(Stopwatch.GetElapsedTime(_motionStartedAt).TotalSeconds / Duration(_motion), 0, 1);
        var scaleX = 1d;
        var scaleY = _autoAnimate ? 1 + 0.012 * Math.Sin(elapsed * 2) : 1;
        var angle = 0d;
        var jump = 0d;
        var pinch = 0d;
        switch (_motion)
        {
            case CrabMotion.Pinch:
                pinch = Math.Sin(progress * Math.PI * 6) * 13;
                break;
            case CrabMotion.Spin:
                angle = progress * progress * (3 - 2 * progress) * Math.PI * 2;
                // 转动时稍微缩小，完整轮廓始终留在 100×100 窗口内。
                scaleX = scaleY = 1 - 0.22 * Math.Sin(progress * Math.PI);
                break;
            case CrabMotion.Jump:
                var height = Math.Sin(progress * Math.PI);
                jump = -Math.Min(Bounds.Width, Bounds.Height) * 0.06 * height;
                scaleX = 1 - 0.04 * height;
                scaleY = 1 + 0.04 * height;
                break;
        }

        var size = Math.Min(Bounds.Width, Bounds.Height) * 0.82 / 512;
        var transform = Matrix.CreateTranslation(-256, -256)
            * Matrix.CreateScale(size * scaleX, size * scaleY)
            * Matrix.CreateRotation(angle)
            * Matrix.CreateTranslation(Bounds.Width / 2, Bounds.Height / 2 + jump);
        using (context.PushTransform(transform))
        {
            DrawSide(context, pinch);
            using (context.PushTransform(Mirror))
                DrawSide(context, pinch);
            context.DrawGeometry(Coral, null, Body);
            context.DrawGeometry(Face, null, Eye);
            using (context.PushTransform(Matrix.CreateTranslation(150, 0)))
                context.DrawGeometry(Face, null, Eye);
            context.DrawGeometry(null, SmilePen, Smile);
        }
    }

    private static void DrawSide(DrawingContext context, double pinch)
    {
        context.DrawGeometry(DarkCoral, null, Arm);
        context.DrawGeometry(Coral, null, OuterLeg);
        context.DrawGeometry(Coral, null, MiddleLeg);
        context.DrawGeometry(Coral, null, InnerLeg);
        using (context.PushTransform(RotateAround(86, 158, -pinch * 0.35)))
            context.DrawGeometry(DarkCoral, null, BackClaw);
        using (context.PushTransform(RotateAround(64, 154, pinch)))
            context.DrawGeometry(Coral, null, FrontClaw);
    }

    private static Matrix RotateAround(double x, double y, double degrees)
        => Matrix.CreateTranslation(-x, -y)
           * Matrix.CreateRotation(degrees * Math.PI / 180)
           * Matrix.CreateTranslation(x, y);
}
