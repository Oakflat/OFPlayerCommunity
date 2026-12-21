using System.Numerics;
using Microsoft.UI.Composition;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using OFPlayer.WinUI.Core.Immersive;
using OFPlayer.WinUI.Core.Lyrics;
using Windows.Foundation;
using Windows.UI;
using Windows.UI.Text;

namespace OFPlayer_WinUI.Views.Immersive;

/// <summary>
/// Pure native WinUI 3 immersive lyrics stage: line construction, responsive typography,
/// hover/click/wheel interaction; damped scroll, word karaoke sweeps, and per-line edge fade
/// live in <c>ImmersiveLyricsView.Motion.cs</c>.
/// </summary>
public sealed partial class ImmersiveLyricsView : UserControl
{
    private static readonly Color SungColor = Color.FromArgb(252, 255, 255, 255);
    private static readonly Color UnsungColor = Color.FromArgb(97, 255, 255, 255);
    private readonly SolidColorBrush activeTextBrush = new(Color.FromArgb(250, 255, 255, 255));
    private readonly SolidColorBrush pendingTextBrush = new(Color.FromArgb(224, 255, 255, 255));
    private readonly SolidColorBrush normalTextBrush = new(Color.FromArgb(230, 255, 255, 255));
    private readonly SolidColorBrush pastTextBrush = new(Color.FromArgb(199, 255, 255, 255));
    private readonly SolidColorBrush sungBrush = new(SungColor);
    private readonly SolidColorBrush unsungBrush = new(UnsungColor);
    private readonly SolidColorBrush activeSubBrush = new(Color.FromArgb(194, 255, 255, 255));
    private readonly SolidColorBrush pendingSubBrush = new(Color.FromArgb(158, 255, 255, 255));
    private readonly SolidColorBrush idleSubBrush = new(Color.FromArgb(112, 255, 255, 255));
    private readonly SolidColorBrush hoverBgBrush = new(Color.FromArgb(20, 255, 255, 255));
    private readonly SolidColorBrush transparentBrush = new(Color.FromArgb(0, 0, 0, 0));

    private sealed class WordSweepSlot
    {
        public required TextBlock Block { get; init; }
        public required LyricTimeline.Word Word { get; init; }
        public LinearGradientBrush? SweepBrush;
        public GradientStop? StopA;
        public GradientStop? StopB;
    }

    private static readonly Vector4 ScrollCurve = new(0.16f, 1f, 0.30f, 1f);
    private static readonly Vector4 DepthCurve = new(0.22f, 1f, 0.36f, 1f);

    private sealed class LineEntry
    {
        public required int Index { get; init; }
        public required LyricTimeline.DisplayLine Line { get; init; }
        public required Border Root { get; init; }
        public required Visual Visual { get; init; }
        public required CompositionPropertySet Props { get; init; }
        public TextBlock? PlainText { get; init; }
        public LyricWordWrapPanel? TimedWrap { get; init; }
        public List<WordSweepSlot>? TimedWords { get; init; }
        public TextBlock? TranslationBlock { get; init; }
        public TextBlock? RomanBlock { get; init; }
        public double CachedTop;
        public double CachedHeight;
        public float TargetBaseOpacity = float.NaN;
        public float TargetScale = float.NaN;
        public float TargetShiftX = float.NaN;
    }

    private readonly List<LineEntry> entries = new();
    private readonly DispatcherQueueTimer resumeTimer;
    private readonly Visual stageVisual;
    private readonly Compositor compositor;
    private readonly CompositionPropertySet viewportProps;
    private readonly CubicBezierEasingFunction scrollEase;
    private readonly CubicBezierEasingFunction depthEase;

    private IReadOnlyList<LyricTimeline.DisplayLine> lines = Array.Empty<LyricTimeline.DisplayLine>();
    private double alignPosition = ImmersiveLyricViewport.DefaultAlignPosition;
    private long currentTimeMs;
    private long nextConcurrentChangeMs = long.MaxValue;
    private int activeIndex = -1;
    private int focusIndex = -1;
    private int hoveredIndex = -1;
    private bool playing;
    private bool presentationActive;
    private bool userScrolling;
    private bool hasSyncedInitial;
    private bool layoutDirty = true;
    private double viewportOffset;
    private double viewportGoal;
    private double scrollAnimFrom;
    private double scrollAnimTo;
    private long scrollAnimStartTick;
    private double scrollAnimDurationMs;
    private bool scrollAnimActive;
    private double lastFontViewportWidth;

    public event Action<long>? LineClicked;

    public ImmersiveLyricsView()
    {
        InitializeComponent();
        stageVisual = ElementCompositionPreview.GetElementVisual(LyricStage);
        ElementCompositionPreview.SetIsTranslationEnabled(LyricStage, true);
        stageVisual.Properties.InsertVector3("Translation", Vector3.Zero);

        compositor = stageVisual.Compositor;
        scrollEase = Motion.Ease(compositor, ScrollCurve);
        depthEase = Motion.Ease(compositor, DepthCurve);

        viewportProps = compositor.CreatePropertySet();
        viewportProps.InsertScalar("ScrollY", 0f);
        viewportProps.InsertScalar("ViewportHeight", 1f);

        var stageTranslationExpr = compositor.CreateExpressionAnimation("Vector3(0.0, -vp.ScrollY, 0.0)");
        stageTranslationExpr.SetReferenceParameter("vp", viewportProps);
        stageVisual.StartAnimation("Translation", stageTranslationExpr);

        resumeTimer = DispatcherQueue.CreateTimer();
        resumeTimer.IsRepeating = false;
        resumeTimer.Interval = TimeSpan.FromMilliseconds(ImmersiveLyricViewport.ScrollResumeDelayMs);
        resumeTimer.Tick += (_, _) =>
        {
            userScrolling = false;
            if (playing) SyncFocusLine(force: true, immediate: false);
        };

        Unloaded += (_, _) =>
        {
            resumeTimer.Stop();
            SetScrollImmediate(viewportGoal);
        };
    }

    public int LineCount => entries.Count;
    public bool HasTimedWords { get; private set; }

    public void SetPresentationActive(bool active)
    {
        if (presentationActive == active) return;
        presentationActive = active;
        if (!active)
        {
            resumeTimer.Stop();
            userScrolling = false;
            if (hoveredIndex >= 0 && hoveredIndex < entries.Count)
                entries[hoveredIndex].Root.Background = transparentBrush;
            hoveredIndex = -1;
            SetScrollImmediate(viewportGoal);
        }
        else
        {
            layoutDirty = true;
            SyncFocusLine(force: true, immediate: true);
            UpdateLineVisualTargets(instant: true);
        }
    }

    public void SetPlaying(bool isPlaying)
    {
        if (playing == isPlaying) return;
        playing = isPlaying;
        if (playing && presentationActive) SyncFocusLine(force: true, immediate: false);
    }

    public void SetLyrics(IReadOnlyList<LyricTimeline.DisplayLine> nextLines, long positionMs)
    {
        lines = nextLines;
        currentTimeMs = Math.Max(0, positionMs);
        nextConcurrentChangeMs = long.MaxValue;
        activeIndex = -1;
        focusIndex = -1;
        hoveredIndex = -1;
        userScrolling = false;
        hasSyncedInitial = false;
        resumeTimer.Stop();
        viewportGoal = 0;
        SetScrollImmediate(0);

        RebuildLineElements();
        HasTimedWords = entries.Any(static e => e.TimedWords is not null);
        UpdateTime(currentTimeMs, forceImmediateScroll: true);
    }

    public void UpdateTime(long positionMs, bool forceImmediateScroll = false)
    {
        currentTimeMs = Math.Max(0, positionMs);
        if (entries.Count == 0) return;

        var nextActive = LyricTimeline.FindActiveIndex(lines, currentTimeMs / 1000.0);
        var nextFocus = ImmersiveLyricViewport.ResolveFocusIndex(lines, nextActive, currentTimeMs);
        var focusChanged = nextFocus != focusIndex;
        var activeChanged = nextActive != activeIndex;
        var concurrentChanged = currentTimeMs >= nextConcurrentChangeMs;
        activeIndex = nextActive;
        focusIndex = nextFocus;

        if (activeChanged || focusChanged)
            RefreshTextBrushes();

        UpdateTimedWordSweeps();

        if (focusChanged || forceImmediateScroll)
        {
            var immediate = forceImmediateScroll || !hasSyncedInitial || !Motion.Enabled;
            SyncFocusLine(force: forceImmediateScroll, immediate: immediate);
        }

        if (activeChanged || focusChanged || concurrentChanged || forceImmediateScroll)
            UpdateLineVisualTargets(instant: forceImmediateScroll || !Motion.Enabled);
    }

    private void RebuildLineElements()
    {
        foreach (var old in entries)
        {
            old.Visual.StopAnimation("Opacity");
            old.Visual.StopAnimation("Scale");
            old.Visual.StopAnimation("Translation");
            old.Props.StopAnimation("BaseOpacity");
            old.Props.StopAnimation("EdgeT");
            old.Props.Dispose();
        }
        LinesHost.Children.Clear();
        entries.Clear();
        layoutDirty = true;

        var lyricFont = (FontFamily)Resources["ImmersiveLyricFont"];
        var subFont = (FontFamily)Resources["ImmersiveSubLyricFont"];
        var (leadSize, bgSize, transSize, romanSize) = ResolveFontSizes(ViewportRoot.ActualWidth);
        lastFontViewportWidth = ViewportRoot.ActualWidth;

        for (var i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            var idx = i;
            var stack = new StackPanel { Spacing = 6 };
            var align = line.IsDuet ? TextAlignment.Right : TextAlignment.Left;
            var primarySize = line.IsBackground ? bgSize : leadSize;
            var primaryWeight = line.IsBackground ? FontWeights.SemiBold : FontWeights.Bold;
            var bilingual = line.Translation.Length > 0 || line.Roman.Length > 0;

            TextBlock? plainText = null;
            LyricWordWrapPanel? timedWrap = null;
            List<WordSweepSlot>? timedWords = null;

            if (ImmersiveLyricViewport.HasFullWordTiming(line))
            {
                timedWrap = new LyricWordWrapPanel { Alignment = align, HorizontalAlignment = HorizontalAlignment.Stretch };
                timedWords = new List<WordSweepSlot>(line.Words.Count);
                foreach (var word in line.Words)
                {
                    var wordBlock = new TextBlock
                    {
                        Text = word.Text,
                        FontFamily = lyricFont,
                        FontSize = primarySize,
                        FontWeight = primaryWeight,
                        LineHeight = primarySize * (bilingual ? 1.2 : 1.3),
                        IsTextScaleFactorEnabled = false,
                        Foreground = unsungBrush,
                    };
                    timedWords.Add(new WordSweepSlot { Block = wordBlock, Word = word });
                    timedWrap.Children.Add(wordBlock);
                }
                stack.Children.Add(timedWrap);
            }
            else
            {
                plainText = new TextBlock
                {
                    Text = string.IsNullOrEmpty(line.Text) ? " " : line.Text,
                    FontFamily = lyricFont,
                    FontSize = primarySize,
                    FontWeight = primaryWeight,
                    LineHeight = primarySize * (bilingual ? 1.2 : 1.3),
                    IsTextScaleFactorEnabled = false,
                    TextWrapping = TextWrapping.Wrap,
                    TextAlignment = align,
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    Foreground = normalTextBrush,
                };
                stack.Children.Add(plainText);
            }

            TextBlock? transBlock = null;
            if (line.Translation.Length > 0)
            {
                transBlock = new TextBlock
                {
                    Text = line.Translation,
                    FontFamily = subFont,
                    FontSize = transSize,
                    FontWeight = FontWeights.Normal,
                    IsTextScaleFactorEnabled = false,
                    TextWrapping = TextWrapping.Wrap,
                    TextAlignment = align,
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    Foreground = idleSubBrush,
                };
                stack.Children.Add(transBlock);
            }

            TextBlock? romanBlock = null;
            if (line.Roman.Length > 0)
            {
                romanBlock = new TextBlock
                {
                    Text = line.Roman,
                    FontFamily = subFont,
                    FontSize = romanSize,
                    FontWeight = FontWeights.Light,
                    FontStyle = FontStyle.Italic,
                    IsTextScaleFactorEnabled = false,
                    TextWrapping = TextWrapping.Wrap,
                    TextAlignment = align,
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    Foreground = idleSubBrush,
                };
                stack.Children.Add(romanBlock);
            }

            var border = new Border
            {
                Padding = new Thickness(28, 11, 28, 11),
                CornerRadius = new CornerRadius(10),
                Background = transparentBrush,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                Child = stack,
            };
            border.PointerEntered += (_, _) => OnLineEntered(idx);
            border.PointerExited += (_, _) => OnLineExited(idx);
            border.PointerPressed += (_, e) =>
            {
                if (!e.GetCurrentPoint(border).Properties.IsLeftButtonPressed) return;
                e.Handled = true;
                LineClicked?.Invoke(line.StartMs);
            };

            var visual = ElementCompositionPreview.GetElementVisual(border);
            ElementCompositionPreview.SetIsTranslationEnabled(border, true);
            visual.Properties.InsertVector3("Translation", Vector3.Zero);

            var lineProps = compositor.CreatePropertySet();
            lineProps.InsertScalar("CenterOffsetY", 0f);
            lineProps.InsertScalar("BaseOpacity", 0.14f);
            lineProps.InsertScalar("EdgeT", 0f);

            var edgeExpr = compositor.CreateExpressionAnimation(
                "Clamp(Min((line.CenterOffsetY - vp.ScrollY) / Max(vp.ViewportHeight, 1.0), 1.0 - (line.CenterOffsetY - vp.ScrollY) / Max(vp.ViewportHeight, 1.0)) / 0.30, 0.0, 1.0)");
            edgeExpr.SetReferenceParameter("line", lineProps);
            edgeExpr.SetReferenceParameter("vp", viewportProps);
            lineProps.StartAnimation("EdgeT", edgeExpr);

            var opacityExpr = compositor.CreateExpressionAnimation(
                "line.BaseOpacity * (line.EdgeT * line.EdgeT * (3.0 - 2.0 * line.EdgeT))");
            opacityExpr.SetReferenceParameter("line", lineProps);
            visual.StartAnimation("Opacity", opacityExpr);

            entries.Add(new LineEntry
            {
                Index = idx,
                Line = line,
                Root = border,
                Visual = visual,
                Props = lineProps,
                PlainText = plainText,
                TimedWrap = timedWrap,
                TimedWords = timedWords,
                TranslationBlock = transBlock,
                RomanBlock = romanBlock,
            });
            LinesHost.Children.Add(border);
        }

        DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
        {
            RefreshLineMetrics();
            SyncFocusLine(force: true, immediate: true);
            UpdateLineVisualTargets(instant: true);
        });
    }

    private void OnViewportSizeChanged(object sender, SizeChangedEventArgs e)
    {
        var w = e.NewSize.Width;
        var h = e.NewSize.Height;
        ViewportRoot.Clip = new RectangleGeometry { Rect = new Rect(0, 0, Math.Max(0, w), Math.Max(0, h)) };
        viewportProps.InsertScalar("ViewportHeight", (float)Math.Max(1.0, h));
        TopSpacer.Height = Math.Max(0, h * alignPosition);
        BottomSpacer.Height = Math.Max(0, h * (1.0 - alignPosition));

        if (Math.Abs(w - lastFontViewportWidth) > 24 && entries.Count > 0)
        {
            lastFontViewportWidth = w;
            UpdateResponsiveFontSizes(w);
        }

        layoutDirty = true;
        DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
        {
            RefreshLineMetrics();
            SyncFocusLine(force: !userScrolling, immediate: true);
            UpdateLineVisualTargets(instant: true);
        });
    }

    private void UpdateResponsiveFontSizes(double width)
    {
        var (leadSize, bgSize, transSize, romanSize) = ResolveFontSizes(width);
        foreach (var entry in entries)
        {
            var primary = entry.Line.IsBackground ? bgSize : leadSize;
            var bilingual = entry.Line.Translation.Length > 0 || entry.Line.Roman.Length > 0;
            var lh = primary * (bilingual ? 1.2 : 1.3);
            if (entry.PlainText is not null) { entry.PlainText.FontSize = primary; entry.PlainText.LineHeight = lh; }
            if (entry.TimedWords is not null)
                foreach (var w in entry.TimedWords) { w.Block.FontSize = primary; w.Block.LineHeight = lh; }
            if (entry.TranslationBlock is not null) entry.TranslationBlock.FontSize = transSize;
            if (entry.RomanBlock is not null) entry.RomanBlock.FontSize = romanSize;
        }
    }

    private static (double Lead, double Bg, double Trans, double Roman) ResolveFontSizes(double viewportWidth)
    {
        var w = viewportWidth > 0 ? viewportWidth : 720;
        return (Math.Clamp(w * 0.044, 24, 35), Math.Clamp(w * 0.030, 17, 23), Math.Clamp(w * 0.022, 13.5, 16.5), Math.Clamp(w * 0.019, 12.5, 15));
    }

    private void OnViewportPointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        if (entries.Count == 0) return;
        var props = e.GetCurrentPoint(ViewportRoot).Properties;
        if (props.IsHorizontalMouseWheel || props.MouseWheelDelta == 0) return;

        e.Handled = true;
        if (layoutDirty) RefreshLineMetrics();
        userScrolling = true;
        resumeTimer.Stop();
        resumeTimer.Start();

        var delta = ImmersiveLyricViewport.NormalizeWheelDelta(-props.MouseWheelDelta * 0.65, 0, ViewportRoot.ActualHeight);
        var totalHeight = TopSpacer.Height + LinesHost.ActualHeight + BottomSpacer.Height;
        var currentScroll = ResolveCurrentScrollY();
        viewportGoal = ImmersiveLyricViewport.ClampScrollTarget(ViewportRoot.ActualHeight, totalHeight, currentScroll + delta);
        SetScrollImmediate(viewportGoal);
    }

    private void OnLineEntered(int idx)
    {
        if (hoveredIndex == idx) return;
        if (hoveredIndex >= 0 && hoveredIndex < entries.Count) entries[hoveredIndex].Root.Background = transparentBrush;
        hoveredIndex = idx;
        if (idx >= 0 && idx < entries.Count) entries[idx].Root.Background = hoverBgBrush;
        UpdateLineVisualTargets(instant: !Motion.Enabled);
    }

    private void OnLineExited(int idx)
    {
        if (hoveredIndex != idx) return;
        if (idx >= 0 && idx < entries.Count) entries[idx].Root.Background = transparentBrush;
        hoveredIndex = -1;
        UpdateLineVisualTargets(instant: !Motion.Enabled);
    }
}
