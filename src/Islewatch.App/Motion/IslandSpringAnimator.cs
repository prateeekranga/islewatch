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
/// - Decoupled rounded-rect clip aperture so text NEVER stretches while morphing (MOT-2)
/// - Monotonic generation counter prevents stale batch callbacks from clipping mid-flight expansions (MOT-1)
/// - GPU ShapeVisual rim border synced to the exact animated pill geometry (visible in normal + High Contrast)
/// - GPU Composition sound wave animation (zero UI-thread layout churn, stops on pause/hidden/battery saver)
/// </summary>
public sealed class IslandSpringAnimator
{
    public const float CanvasWidthDip = 760f;
    public const float CanvasHeightDip = 500f;

    private readonly UIElement _clipHost;
    private readonly Visual _clipHostVisual;
    private readonly Compositor _compositor;
    private readonly CompositionRoundedRectangleGeometry _pillGeometry;
    private readonly CompositionSpriteShape _rimShape;
    private readonly CompositionColorBrush _rimBrush;
    private readonly UISettings _uiSettings = new();
    private readonly Microsoft.UI.Dispatching.DispatcherQueue? _dispatcher = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();

    private IslandMetrics _currentMetrics = IslandMetrics.ForState(IslandState.Resting);
    private UIElement? _activeContent;
    private long _animGeneration;
    private bool _forceReducedMotion;
    private bool _waveRunning;
    private UIElement[]? _waveBars;

    public event Action<IslandMetrics>? AnimationSettled;

    public IslandSpringAnimator(UIElement clipHost, UIElement rimOverlayHost)
    {
        _clipHost = clipHost;
        _clipHostVisual = ElementCompositionPreview.GetElementVisual(_clipHost);
        _compositor = _clipHostVisual.Compositor;

        _pillGeometry = _compositor.CreateRoundedRectangleGeometry();
        _pillGeometry.Size = new Vector2((float)_currentMetrics.Width, (float)_currentMetrics.Height);
        _pillGeometry.CornerRadius = new Vector2((float)_currentMetrics.CornerRadius, (float)_currentMetrics.CornerRadius);

        // Bind horizontal centering mathematically on the GPU so expansion stays dead-center with zero phase lag
        var centerExpr = _compositor.CreateExpressionAnimation("Vector2((canvasW - geom.Size.X) * 0.5f, 0.0f)");
        centerExpr.SetScalarParameter("canvasW", CanvasWidthDip);
        centerExpr.SetReferenceParameter("geom", _pillGeometry);
        _pillGeometry.StartAnimation("Offset", centerExpr);

        _clipHostVisual.Clip = _compositor.CreateGeometricClip(_pillGeometry);

        // Crisp 1px pill rim border rendered directly on the GPU using the exact same animated geometry
        _rimBrush = _compositor.CreateColorBrush(Color.FromArgb(0x28, 0xFF, 0xFF, 0xFF));
        _rimShape = _compositor.CreateSpriteShape(_pillGeometry);
        _rimShape.StrokeBrush = _rimBrush;
        _rimShape.StrokeThickness = 1.0f;

        var shapeVisual = _compositor.CreateShapeVisual();
        shapeVisual.Size = new Vector2(CanvasWidthDip, CanvasHeightDip);
        shapeVisual.Shapes.Add(_rimShape);
        ElementCompositionPreview.SetElementChildVisual(rimOverlayHost, shapeVisual);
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
    }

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
            _pillGeometry.StopAnimation("Size");
            _pillGeometry.StopAnimation("CornerRadius");
            _pillGeometry.Size = targetSize;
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
        _pillGeometry.StartAnimation("Size", sizeSpring);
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
