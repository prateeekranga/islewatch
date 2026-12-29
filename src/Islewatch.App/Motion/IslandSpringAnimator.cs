using System.Numerics;
using Islewatch.Core.State;
using Islewatch.Core.Theme;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Hosting;
using Windows.UI;
using Windows.UI.ViewManagement;

namespace Islewatch.App.Motion;

/// <summary>
/// GPU-accelerated Composition spring animator implementing PRD §5.2 (MOT-1..MOT-5):
/// - Decoupled clip aperture so text NEVER stretches while morphing (MOT-2)
/// - Notch shape: the rounded rectangle starts above the screen edge, so only its bottom corners show, and two
///   small flares join its sides to the edge
/// - Monotonic generation counter prevents stale batch callbacks from clipping mid-flight expansions (MOT-1)
/// - GPU ShapeVisual rim border synced to the exact animated geometry (visible in normal + High Contrast)
/// - GPU Composition sound wave animation (zero UI-thread layout churn, stops on pause/hidden/battery saver)
/// </summary>
public sealed class IslandSpringAnimator
{
    public const float CanvasWidthDip = 760f;
    public const float CanvasHeightDip = 500f;
    private const float FlareDip = (float)IslandMetrics.FlareRadius;
    private const float HiddenTopDip = 48f; // must be larger than every corner radius

    // Both sides land on whole pixels, so there is never a visible seam between the body and its flares.
    private const string LeftEdge = "(Round((canvasW - shape.Size.X) * 0.5 * shape.Scale) / shape.Scale)";
    private const string RightEdge = "(Round((canvasW + shape.Size.X) * 0.5 * shape.Scale) / shape.Scale)";

    private readonly UIElement _clipHost;
    private readonly Visual _clipHostVisual;
    private readonly Compositor _compositor;
    private readonly CompositionPropertySet _shape; // the springs drive this; the clip, rim and flares follow it
    private readonly CompositionRoundedRectangleGeometry _pillGeometry;
    private readonly CompositionSpriteShape _rimShape;
    private readonly List<(CompositionSpriteShape Shape, CompositionEllipseGeometry Arc)> _flareRims = [];
    private readonly CompositionColorBrush _rimBrush;
    private readonly CompositionColorBrush _surfaceBrush;
    private readonly UISettings _uiSettings = new();
    private readonly Microsoft.UI.Dispatching.DispatcherQueue? _dispatcher = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();

    private IslandMetrics _currentMetrics = IslandMetrics.ForState(IslandState.Resting);
    private UIElement? _activeContent;
    private long _animGeneration;
    private bool _forceReducedMotion;
    private bool _waveRunning;
    private UIElement[]? _waveBars;

    public event Action<IslandMetrics>? AnimationSettled;

    public IslandSpringAnimator(UIElement clipHost, UIElement rimOverlayHost, UIElement flareHost)
    {
        _clipHost = clipHost;
        _clipHostVisual = ElementCompositionPreview.GetElementVisual(_clipHost);
        _compositor = _clipHostVisual.Compositor;

        _shape = _compositor.CreatePropertySet();
        _shape.InsertVector2("Size", new Vector2((float)_currentMetrics.Width, (float)_currentMetrics.Height));
        _shape.InsertScalar("Scale", 1f);

        // Bind position and size mathematically on the GPU so expansion stays dead-center with zero phase lag
        _pillGeometry = _compositor.CreateRoundedRectangleGeometry();
        _pillGeometry.CornerRadius = new Vector2((float)_currentMetrics.CornerRadius);
        FollowShape(_pillGeometry, "Offset", $"Vector2({LeftEdge}, -hiddenTop)");
        FollowShape(_pillGeometry, "Size", $"Vector2({RightEdge} - {LeftEdge}, shape.Size.Y + hiddenTop)");

        _clipHostVisual.Clip = _compositor.CreateGeometricClip(_pillGeometry);

        // Crisp rim border rendered directly on the GPU using the exact same animated geometry. It starts below the
        // flares, which carry the rim on to the screen edge themselves.
        _rimBrush = _compositor.CreateColorBrush();
        _rimShape = _compositor.CreateSpriteShape(_pillGeometry);
        _rimShape.StrokeBrush = _rimBrush;
        _rimShape.Offset = new Vector2(0f, -FlareDip);

        var shapeVisual = _compositor.CreateShapeVisual();
        shapeVisual.Offset = new Vector3(0f, FlareDip, 0f);
        shapeVisual.Size = new Vector2(CanvasWidthDip, CanvasHeightDip - FlareDip);
        shapeVisual.Shapes.Add(_rimShape);
        ElementCompositionPreview.SetElementChildVisual(rimOverlayHost, shapeVisual);

        _surfaceBrush = _compositor.CreateColorBrush();
        var leftFlare = CreateFlare(circleCenterX: 0f);
        var rightFlare = CreateFlare(circleCenterX: FlareDip);
        FollowShape(leftFlare, "Offset", $"Vector3({LeftEdge} - flare, 0, 0)");
        FollowShape(rightFlare, "Offset", $"Vector3({RightEdge}, 0, 0)");

        var flares = _compositor.CreateContainerVisual();
        flares.Children.InsertAtTop(leftFlare);
        flares.Children.InsertAtTop(rightFlare);
        ElementCompositionPreview.SetElementChildVisual(flareHost, flares);
    }

    private void FollowShape(CompositionObject target, string property, string expression)
    {
        var follow = _compositor.CreateExpressionAnimation(expression);
        follow.SetReferenceParameter("shape", _shape);
        follow.SetScalarParameter("canvasW", CanvasWidthDip);
        follow.SetScalarParameter("hiddenTop", HiddenTopDip);
        follow.SetScalarParameter("flare", FlareDip);
        target.StartAnimation(property, follow);
    }

    /// <summary>
    /// A square with a quarter circle cut out of it. Composition shapes cannot be subtracted from each other, so it is
    /// drawn as a thick ring around that circle, and the edges of the visual cut off the rest.
    /// </summary>
    private ShapeVisual CreateFlare(float circleCenterX)
    {
        var visual = _compositor.CreateShapeVisual();
        visual.Size = new Vector2(FlareDip);

        var ring = _compositor.CreateEllipseGeometry();
        ring.Center = new Vector2(circleCenterX, FlareDip);
        ring.Radius = new Vector2(FlareDip * 1.25f);
        var fill = _compositor.CreateSpriteShape(ring);
        fill.StrokeBrush = _surfaceBrush;
        fill.StrokeThickness = FlareDip * 0.5f;
        visual.Shapes.Add(fill);

        var arc = _compositor.CreateEllipseGeometry();
        arc.Center = ring.Center;
        var rim = _compositor.CreateSpriteShape(arc);
        rim.StrokeBrush = _rimBrush;
        visual.Shapes.Add(rim);
        _flareRims.Add((rim, arc));
        return visual;
    }

    public bool ForceReducedMotion
    {
        get => _forceReducedMotion;
        set => _forceReducedMotion = value;
    }

    public bool IsReducedMotion => _forceReducedMotion || !_uiSettings.AnimationsEnabled;

    public void SetRimColor(Color color, float thickness = 1.0f)
    {
        _rimBrush.Color = color;
        _rimShape.StrokeThickness = thickness;
        foreach (var (shape, arc) in _flareRims)
        {
            // The clip hides the outer half of the body's rim, so the flares draw only the inner half.
            shape.StrokeThickness = thickness * 0.5f;
            arc.Radius = new Vector2(FlareDip + (thickness * 0.25f));
        }
    }

    /// <summary>Must match the background behind the content, so the flares and the body read as one shape.</summary>
    public void SetSurfaceColor(Color color) => _surfaceBrush.Color = color;

    public void SetScale(double dpiScale) => _shape.InsertScalar("Scale", (float)dpiScale);

    /// <summary>
    /// Redirects the running spring smoothly from its current in-flight velocity to target metrics (MOT-1).
    /// Leaving InitialValue = null guarantees seamless mid-flight interruption.
    /// Generation counter ensures superseded batches never emit stale AnimationSettled events.
    /// </summary>
    public void AnimateTo(IslandMetrics target, bool usePlayfulSpring = false)
    {
        _currentMetrics = target;
        long gen = ++_animGeneration;

        var targetSize = new Vector2((float)Math.Max(0, target.Width), (float)Math.Max(0, target.Height));
        var targetRadius = new Vector2((float)Math.Max(0, target.CornerRadius), (float)Math.Max(0, target.CornerRadius));

        if (IsReducedMotion)
        {
            _shape.StopAnimation("Size");
            _pillGeometry.StopAnimation("CornerRadius");
            _shape.InsertVector2("Size", targetSize);
            _pillGeometry.CornerRadius = targetRadius;
            AnimationSettled?.Invoke(target);
            return;
        }

        float damping = usePlayfulSpring ? DesignTokens.SpringPlayfulDamping : DesignTokens.SpringSizeDamping;
        int periodMs = usePlayfulSpring ? DesignTokens.SpringPlayfulPeriodMs : DesignTokens.SpringSizePeriodMs;

        var sizeSpring = _compositor.CreateSpringVector2Animation();
        sizeSpring.DampingRatio = damping;
        sizeSpring.Period = TimeSpan.FromMilliseconds(periodMs);
        sizeSpring.FinalValue = targetSize;

        var radiusSpring = _compositor.CreateSpringVector2Animation();
        radiusSpring.DampingRatio = damping;
        radiusSpring.Period = TimeSpan.FromMilliseconds(periodMs);
        radiusSpring.FinalValue = targetRadius;

        var batch = _compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
        var capturedTarget = target;
        void OnBatchCompleted(object sender, CompositionBatchCompletedEventArgs args)
        {
            batch.Completed -= OnBatchCompleted;
            if (gen == _animGeneration)
            {
                AnimationSettled?.Invoke(capturedTarget);
            }
            DeferDispose(batch);
        }
        batch.Completed += OnBatchCompleted;
        _shape.StartAnimation("Size", sizeSpring);
        _pillGeometry.StartAnimation("CornerRadius", radiusSpring);
        batch.End();
    }

    /// <summary>
    /// PRD §5.2 content choreography using reference-identity tracking (never reads static Visual.Opacity),
    /// eliminating blank-pill races on rapid state interruption.
    /// </summary>
    public void CrossFadeContent(UIElement? outgoing, UIElement? incoming)
    {
        _activeContent = incoming;

        if (outgoing is not null && !ReferenceEquals(outgoing, incoming))
        {
            var outVis = ElementCompositionPreview.GetElementVisual(outgoing);
            var fadeOut = _compositor.CreateScalarKeyFrameAnimation();
            fadeOut.InsertKeyFrame(1.0f, 0.0f);
            fadeOut.Duration = TimeSpan.FromMilliseconds(IsReducedMotion ? DesignTokens.ReducedMotionFadeMs : DesignTokens.ContentFadeOutMs);
            var batch = _compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
            var capturedOut = outgoing;
            void OnFadeOutCompleted(object sender, CompositionBatchCompletedEventArgs args)
            {
                batch.Completed -= OnFadeOutCompleted;
                if (!ReferenceEquals(capturedOut, _activeContent))
                {
                    capturedOut.Visibility = Visibility.Collapsed;
                }
                DeferDispose(batch);
            }
            batch.Completed += OnFadeOutCompleted;
            outVis.StartAnimation("Opacity", fadeOut);
            batch.End();
        }

        if (incoming is not null)
        {
            incoming.Visibility = Visibility.Visible;
            var inVis = ElementCompositionPreview.GetElementVisual(incoming);
            inVis.StopAnimation("Opacity");
            // High #11: start at 0.0f with SetInitialValueBeforeDelay so there is zero 60ms full-opacity flash!
            inVis.Opacity = 0.0f;

            var fadeIn = _compositor.CreateScalarKeyFrameAnimation();
            fadeIn.InsertKeyFrame(0.0f, 0.0f);
            fadeIn.InsertKeyFrame(1.0f, 1.0f);
            fadeIn.DelayBehavior = AnimationDelayBehavior.SetInitialValueBeforeDelay;
            fadeIn.DelayTime = TimeSpan.FromMilliseconds(IsReducedMotion ? 0 : DesignTokens.ContentFadeInDelayMs);
            fadeIn.Duration = TimeSpan.FromMilliseconds(IsReducedMotion ? DesignTokens.ReducedMotionFadeMs : DesignTokens.ContentFadeInMs);
            inVis.StartAnimation("Opacity", fadeIn);

            if (!IsReducedMotion)
            {
                ElementCompositionPreview.SetIsTranslationEnabled(incoming, true);
                var slide = _compositor.CreateSpringVector3Animation();
                slide.InitialValue = new Vector3(0f, -6f, 0f);
                slide.FinalValue = Vector3.Zero;
                slide.DampingRatio = DesignTokens.SpringMoveDamping;
                slide.Period = TimeSpan.FromMilliseconds(DesignTokens.SpringMovePeriodMs);
                inVis.StartAnimation("Translation", slide);
            }
        }
    }

    private void DeferDispose(CompositionScopedBatch batch)
    {
        if (_dispatcher is not null)
        {
            _dispatcher.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
            {
                try { batch.Dispose(); } catch { }
            });
        }
    }

    /// <summary>
    /// Runs the 3-bar music equalizer entirely on the GPU via Composition Scale.Y animations (0% UI-thread layout CPU).
    /// </summary>
    public void StartSoundWave(UIElement bar1, UIElement bar2, UIElement bar3)
    {
        _waveBars = [bar1, bar2, bar3];
        if (_waveRunning) return;
        _waveRunning = true;

        float[] delaysMs = [0f, 140f, 280f];
        float[] durationsMs = [580f, 460f, 640f];

        for (int i = 0; i < 3; i++)
        {
            var vis = ElementCompositionPreview.GetElementVisual(_waveBars[i]);
            vis.CenterPoint = new Vector3(1f, 7f, 0f);

            var anim = _compositor.CreateScalarKeyFrameAnimation();
            anim.InsertKeyFrame(0.0f, 0.35f);
            anim.InsertKeyFrame(0.5f, 1.0f);
            anim.InsertKeyFrame(1.0f, 0.35f);
            anim.DelayTime = TimeSpan.FromMilliseconds(delaysMs[i]);
            anim.Duration = TimeSpan.FromMilliseconds(durationsMs[i]);
            anim.IterationBehavior = AnimationIterationBehavior.Forever;
            vis.StartAnimation("Scale.Y", anim);
        }
    }

    public void StopSoundWave()
    {
        if (!_waveRunning || _waveBars is null) return;
        _waveRunning = false;

        foreach (var bar in _waveBars)
        {
            var vis = ElementCompositionPreview.GetElementVisual(bar);
            vis.StopAnimation("Scale.Y");
            vis.Scale = Vector3.One;
        }
    }
}
