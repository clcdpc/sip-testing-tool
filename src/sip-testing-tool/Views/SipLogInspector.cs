using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Styling;
using AvaloniaEdit;
using AvaloniaEdit.Document;
using AvaloniaEdit.Rendering;
using Clc.Sip.Helpers;

namespace Clc.Sip.Desktop.Views;

public sealed class SipLogInspector : IDisposable
{
    private readonly TextEditor editor;
    private readonly MessageFieldsPanel panel;
    private readonly MessageMargin margin;
    private readonly InspectionLayer overlay;
    private TextDocument? document;
    private SipLogField? hover;
    private SipLogField? dismissed;
    private Point? pointerPosition;
    private ToolTip? help;
    private bool previewingDetail;
    private SipLogField? pinned;
    private DocumentLine? expandedLine;
    private string? expandedText;
    private int cachedLineNumber;
    private string? cachedLine;
    public SipLogField? HoveredField => hover;
    public SipLogField? PinnedField => pinned;
    public event Action<bool>? ExpansionChanged;
    public event Action? FocusFallbackRequested;

    public SipLogInspector(TextEditor editor, MessageFieldsPanel panel)
    {
        this.editor = editor;
        this.panel = panel;
        editor.Options.AcceptsTab = false;
        editor.IsTabStop = false;
        editor.TextArea.IsTabStop = false;
        KeyboardNavigation.SetTabNavigation(editor.TextArea, KeyboardNavigationMode.Continue);
        margin = new MessageMargin(this);
        overlay = new InspectionLayer(this) { IsHitTestVisible = false, Focusable = false };
        editor.TextArea.LeftMargins.Insert(0, margin);
        editor.TextArea.TextView.InsertLayer(overlay, KnownLayer.Text, LayerInsertionPosition.Above);
        editor.TextArea.TextView.VisualLinesChanged += GeometryChanged;
        editor.TextArea.TextView.ScrollOffsetChanged += Scrolled;
        editor.TextArea.TextView.PointerMoved += PointerMoved;
        editor.TextArea.TextView.PointerExited += PointerExited;
        editor.TextArea.TextView.PointerPressed += PointerPressed;
        editor.TextArea.SelectionChanged += SelectionChanged;
        editor.DocumentChanged += DocumentChanged;
        panel.CollapseRequested += Collapse;
        panel.DetailHovered += DetailHovered;
        DocumentChanged(this, EventArgs.Empty);
    }

    private void DocumentChanged(object? sender, EventArgs args)
    {
        if (document != null) { document.TextChanged -= TextChanged; }
        document = editor.Document;
        if (document != null) { document.TextChanged += TextChanged; }
        Collapse();
        SetHover(null);
        TextChanged(sender, args);
    }

    private void TextChanged(object? sender, EventArgs args)
    {
        cachedLine = null;
        if (document?.TextLength == 0 || expandedLine?.IsDeleted == true) { Collapse(); }
        if (pinned != null && pinned.Offset + pinned.Length > (document?.TextLength ?? 0)) { pinned = null; }
        // An append during Find can leave the trigger and viewport unchanged.
        var trigger = hover ?? dismissed;
        if (previewingDetail || (trigger != null && FindField(trigger.Offset) != trigger)) { SetHover(null); }
        margin.RefreshMessages();
    }

    internal DocumentLine? MessageAtOffset(int offset)
    {
        if (document == null || offset < 0 || offset > document.TextLength) { return null; }
        var line = document.GetLineByOffset(offset);
        return line.Length >= 4 && IsMessage(document.GetText(line.Offset, 4)) ? line : null;
    }

    internal bool IsExpanded(DocumentLine? line) => line != null && line == expandedLine && LineText(line) == expandedText;

    public void ExpandMessageAtOffset(int offset)
    {
        if (MessageAtOffset(offset) is not { } line || document == null) { return; }
        if (IsExpanded(line)) { Collapse(); return; }
        var text = LineText(line);
        if (previewingDetail) { SetHover(null); }
        expandedLine = line;
        expandedText = text;
        var number = document.Lines.Take(line.LineNumber).Count(candidate => candidate.Length >= 4 && IsMessage(document.GetText(candidate.Offset, 4)));
        panel.ShowMessage(SipLogFields.DescribeMessage(text[4..]),
            $"{(text.StartsWith("--> ", StringComparison.Ordinal) ? "Sent" : "Received")} message {number}");
        ExpansionChanged?.Invoke(true);
        margin.RefreshButtons();
        panel.FocusProperties();
    }

    public void Collapse()
    {
        var restoreFocus = panel.IsKeyboardFocusWithin;
        var messageLine = expandedLine;
        if (previewingDetail) { SetHover(null); }
        expandedLine = null;
        expandedText = null;
        ExpansionChanged?.Invoke(false);
        if (restoreFocus) { editor.UpdateLayout(); }
        margin.RefreshButtons();
        if (restoreFocus) { RestoreMessageFocus(messageLine); }
    }

    public void FocusMessages()
    {
        if (expandedLine != null)
        {
            panel.FocusProperties();
            return;
        }
        editor.UpdateLayout();
        margin.RefreshButtons();
        if (margin.FocusMessage(null)) { return; }
        var lastMessage = document?.Lines.LastOrDefault(line => line.Length >= 4 && IsMessage(document.GetText(line.Offset, 4)));
        if (lastMessage != null)
        {
            editor.ScrollToLine(lastMessage.LineNumber);
            editor.UpdateLayout();
            margin.RefreshButtons();
        }
        RestoreMessageFocus(lastMessage);
    }

    private void RestoreMessageFocus(DocumentLine? preferredLine = null)
    {
        if (!margin.FocusMessage(preferredLine)) { FocusFallbackRequested?.Invoke(); }
    }

    public void InspectOffset(int offset, bool pin = false) => InspectOffset(offset, pin, null);

    private void InspectOffset(int offset, bool pin, Point? position)
    {
        pointerPosition = position;
        var field = FindField(offset);
        if (pin)
        {
            pinned = field;
            RefreshTheme();
        }
        SetHover(field, triggerOffset: offset);
    }

    private string LineText(DocumentLine line)
    {
        if (cachedLine == null || cachedLineNumber != line.LineNumber)
        {
            cachedLineNumber = line.LineNumber;
            cachedLine = editor.Document.GetText(line);
        }
        return cachedLine;
    }

    private SipLogField? FindField(int offset)
    {
        if (document == null || offset < 0 || offset >= document.TextLength) { return null; }
        var line = document.GetLineByOffset(offset);
        var relative = SipLogFields.Find(LineText(line), offset - line.Offset);
        if (relative == null) { return null; }
        return relative with
        {
            Offset = relative.Offset + line.Offset,
            FlagGroup = relative.FlagGroup == null ? null : relative.FlagGroup with { Offset = relative.FlagGroup.Offset + line.Offset }
        };
    }

    private void DetailHovered(SipLogDetail? detail)
    {
        if (detail == null || detail.Length == 0 || expandedLine is not { IsDeleted: false } line ||
            document == null || LineText(line) != expandedText)
        {
            if (previewingDetail) { SetHover(null); }
            return;
        }

        // Detail offsets exclude the four-character sent/received prefix. The table can
        // describe a whole flag group or just one component of a larger field.
        var messageStart = line.Offset + 4;
        var offset = messageStart + detail.Offset;
        var field = detail.Children is [{ IsFlag: true } first, ..]
            ? FindField(messageStart + first.Offset)
            : FindField(offset);
        if (field == null || field.Offset != offset || field.Length != detail.Length)
        {
            field = new SipLogField(offset, detail.Name, detail.Description, detail.Length, FlagGroup: field?.FlagGroup);
        }
        var view = editor.TextArea.TextView;
        var viewport = new Rect(view.Bounds.Size);
        if (view.VisualLinesValid && !Rects(view, offset, detail.Length).Any(rect => viewport.Intersects(rect)))
        {
            editor.ScrollTo(line.LineNumber, offset - line.Offset + 1);
        }
        SetHover(field, fromDetails: true);
    }

    private void SetHover(SipLogField? field, bool fromDetails = false, int triggerOffset = -1)
    {
        if (field != null && field == dismissed && !fromDetails) { return; }
        if (dismissed == null && hover == field && previewingDetail == fromDetails) { return; }
        editor.TextArea.TextView.LayoutUpdated -= ValidateTrigger;
        dismissed = null;
        hover = field;
        previewingDetail = fromDetails;
        if (help != null)
        {
            help.PointerMoved -= HelpPointerMoved;
            help.PointerExited -= PointerExited;
            (help.Parent as OverlayLayer)?.Children.Remove(help);
            help = null;
        }
        if (field != null && !fromDetails)
        {
            ShowHelp(field.Description, triggerOffset);
            editor.TextArea.TextView.LayoutUpdated += ValidateTrigger;
        }
        overlay.InvalidateVisual();
    }

    private void ShowHelp(string description, int offset)
    {
        var view = editor.TextArea.TextView;
        if (!view.VisualLinesValid || OverlayLayer.GetOverlayLayer(editor) is not { } layer) { return; }
        var cell = Rects(view, offset, 1).FirstOrDefault().Intersect(new Rect(view.Bounds.Size));
        if (cell.Width <= 0 || cell.Height <= 0 || view.TranslatePoint(cell.TopLeft, layer) is not { } start) { return; }

        // Share an edge with the triggering text row. Both surfaces live in the
        // same window, so crossing that edge needs neither a timer nor a focus change.
        var window = TopLevel.GetTopLevel(view)!;
        var size = window.ClientSize;
        if (help == null)
        {
            // Match the fractional text edge exactly. Rounding inward steals clicks
            // from the trigger and rounding outward leaves a gap during traversal.
            help = new ToolTip { Opacity = 1, MaxWidth = 520, Content = description, UseLayoutRounding = false };
            help.PointerMoved += HelpPointerMoved;
            help.PointerExited += PointerExited;
            layer.Children.Add(help);
            help.Measure(size);
        }
        var top = start.Y;
        var below = top + cell.Height;
        var available = Math.Max(top, size.Height - below);
        if (help.Content is ScrollViewer || help.DesiredSize.Height > available)
        {
            help.MaxHeight = available;
            if (help.Content is not ScrollViewer)
            {
                help.Content = new ScrollViewer { Content = new TextBlock { Text = description, TextWrapping = TextWrapping.Wrap } };
                help.Measure(size);
            }
        }
        var x = Math.Clamp(start.X - 16, 0, Math.Max(0, size.Width - help.DesiredSize.Width));
        var above = top - help.DesiredSize.Height;
        Canvas.SetLeft(help, x);
        Canvas.SetTop(help, above >= 0 ? above : below);
    }

    private void HelpPointerMoved(object? sender, PointerEventArgs args) => pointerPosition = args.GetPosition(null);

    internal void DismissHelp()
    {
        if (previewingDetail || hover == null) { return; }
        var field = hover;
        SetHover(null);
        dismissed = field;
        editor.TextArea.TextView.LayoutUpdated += ValidateTrigger;
        // The help may have covered another wrapped row of this very field.
        ValidateTrigger(this, EventArgs.Empty);
    }

    private void ValidateTrigger(object? sender, EventArgs args)
    {
        // Scrolling and resizing can move text under a stationary pointer.
        // Wait for the new visual lines and viewport before testing the field.
        var view = editor.TextArea.TextView;
        var field = hover ?? dismissed;
        if (field == null || !view.VisualLinesValid) { return; }
        // A pointer over the help (or an explicit InspectOffset call) has no current text hit.
        if (help?.IsPointerOver == true || pointerPosition is not { } position)
        {
            var viewport = new Rect(view.Bounds.Size);
            if (!Rects(view, field.Offset, field.Length).Any(rect => viewport.Intersects(rect))) { SetHover(null); }
            return;
        }
        if (TopLevel.GetTopLevel(view)?.TranslatePoint(position, view) is not { } point ||
            PointerOffset(point) is not int offset || offset < field.Offset || offset >= field.Offset + field.Length)
        {
            SetHover(null);
            return;
        }
        if (hover != null) { ShowHelp(field.Description, offset); }
    }

    private void InspectPointer(PointerEventArgs args, bool pin = false)
    {
        var offset = PointerOffset(args.GetPosition(editor.TextArea.TextView));
        InspectOffset(offset ?? -1, pin, args.GetPosition(null));
    }

    internal int? PointerOffset(Point point)
    {
        var view = editor.TextArea.TextView;
        if (document == null || !view.VisualLinesValid || !new Rect(view.Bounds.Size).ContainsExclusive(point)) { return null; }
        // Use the character under the pointer, even on the right half of its cell.
        var position = view.GetPositionFloor(point + view.ScrollOffset);
        if (!position.HasValue) { return null; }
        var offset = document.GetOffset(position.Value.Location);
        // A wrapped row's empty tail can map to the first character of the next row.
        return offset < document.TextLength && Rects(view, offset, 1).Any(rect => rect.Contains(point)) ? offset : null;
    }

    private void PointerMoved(object? sender, PointerEventArgs args)
    {
        if (!editor.TextArea.Selection.IsEmpty && args.GetCurrentPoint(editor).Properties.IsLeftButtonPressed)
        {
            pinned = null;
            SetHover(null);
            return;
        }
        InspectPointer(args);
    }

    private void PointerExited(object? sender, PointerEventArgs args)
    {
        if (help != null)
        {
            if (sender != help && new Rect(help.Bounds.Size).Contains(args.GetPosition(help))) { return; }
            if (sender == help && PointerOffset(args.GetPosition(editor.TextArea.TextView)) is int offset && FindField(offset) == hover)
            {
                pointerPosition = args.GetPosition(null);
                return;
            }
        }
        SetHover(null);
    }

    private void PointerPressed(object? sender, PointerPressedEventArgs args)
    {
        if (args.GetCurrentPoint(editor).Properties.IsLeftButtonPressed) { InspectPointer(args, true); }
    }

    private void SelectionChanged(object? sender, EventArgs args)
    {
        if (!editor.TextArea.Selection.IsEmpty) { ClearPin(); }
    }

    internal void ClearPin()
    {
        pinned = null;
        overlay.InvalidateVisual();
    }

    public void RefreshTheme()
    {
        overlay.InvalidateVisual();
        margin.RefreshButtons();
    }

    private void GeometryChanged(object? sender, EventArgs args)
    {
        overlay.InvalidateVisual();
        margin.RefreshButtons();
    }

    private void Scrolled(object? sender, EventArgs args)
    {
        overlay.InvalidateVisual();
        // ScrollOffsetChanged still exposes the previous visual lines. Update
        // the expander controls in VisualLinesChanged, after the new viewport is measured.
    }

    public void Draw(TextView textView, DrawingContext context)
    {
        if (!textView.VisualLinesValid) { return; }
        var pin = previewingDetail ? null : pinned;
        var field = pin ?? hover;
        if (field == null || field.Offset + field.Length > (document?.TextLength ?? 0)) { return; }
        var dark = Application.Current?.ActualThemeVariant == ThemeVariant.Dark;
        var outline = new Pen(dark ? Brushes.LightSteelBlue : Brushes.SteelBlue, 1,
            pin == null ? new DashStyle([2, 2], 0) : null);
        if (field.FlagGroup is { } group)
        {
            var cellPen = new Pen(dark ? new SolidColorBrush(Color.FromArgb(75, 160, 180, 200)) : new SolidColorBrush(Color.FromArgb(65, 60, 85, 110)), 1);
            for (var i = 0; i < group.Value.Length; i++)
            {
                foreach (var rect in Rects(textView, group.Offset + i, 1))
                {
                    context.DrawRectangle(null, cellPen, rect);
                    if (group.IsSet(i) || !group.IsValid(i))
                    {
                        var underline = group.IsSet(i) ? outline : new Pen(dark ? Brushes.SandyBrown : Brushes.DarkGoldenrod, 2);
                        context.DrawLine(underline, rect.BottomLeft, rect.BottomRight);
                    }
                }
            }
        }
        foreach (var rect in Rects(textView, field.Offset, field.Length)) { context.DrawRectangle(null, outline, rect.Inflate(new Thickness(1, 0))); }
    }

    private static IEnumerable<Rect> Rects(TextView view, int offset, int length) =>
        BackgroundGeometryBuilder.GetRectsForSegment(view, new SimpleSegment(offset, length), false);

    private static bool IsMessage(string text) => text.StartsWith("--> ", StringComparison.Ordinal) || text.StartsWith("<-- ", StringComparison.Ordinal);

    public void Dispose()
    {
        if (document != null) { document.TextChanged -= TextChanged; }
        editor.DocumentChanged -= DocumentChanged;
        editor.TextArea.TextView.PointerMoved -= PointerMoved;
        editor.TextArea.TextView.PointerExited -= PointerExited;
        editor.TextArea.TextView.PointerPressed -= PointerPressed;
        editor.TextArea.SelectionChanged -= SelectionChanged;
        panel.CollapseRequested -= Collapse;
        panel.DetailHovered -= DetailHovered;
        editor.TextArea.TextView.VisualLinesChanged -= GeometryChanged;
        editor.TextArea.TextView.ScrollOffsetChanged -= Scrolled;
        editor.TextArea.TextView.Layers.Remove(overlay);
        editor.TextArea.LeftMargins.Remove(margin);
        SetHover(null);
    }

    // Keep outlines in their own layer so moving the pointer never rewrites or
    // invalidates formatted text, and does not depend on the caret blinking.
    private sealed class InspectionLayer(SipLogInspector owner) : Control
    {
        public override void Render(DrawingContext context) => owner.Draw(owner.editor.TextArea.TextView, context);
    }

    private sealed class MessageMargin : Canvas
    {
        private readonly SipLogInspector owner;
        private readonly Dictionary<DocumentLine, int> messageNumbers = new();
        private readonly Dictionary<DocumentLine, Button> buttons = new();

        public MessageMargin(SipLogInspector owner)
        {
            this.owner = owner;
            Width = 25;
            Background = Brushes.Transparent;
            Cursor = new Cursor(StandardCursorType.Arrow);
            ClipToBounds = true;
        }

        public void RefreshMessages()
        {
            messageNumbers.Clear();
            if (owner.document != null)
            {
                foreach (var line in owner.document.Lines)
                {
                    if (line.Length >= 4 && IsMessage(owner.document.GetText(line.Offset, 4))) { messageNumbers.Add(line, messageNumbers.Count + 1); }
                }
            }
            RefreshButtons();
        }

        public bool FocusMessage(DocumentLine? preferredLine)
        {
            if (preferredLine is { IsDeleted: false } && buttons.TryGetValue(preferredLine, out var preferred) && preferred.Focus(NavigationMethod.Tab)) { return true; }
            return buttons.Where(pair => !pair.Key.IsDeleted).OrderBy(pair => pair.Key.LineNumber).Any(pair => pair.Value.Focus(NavigationMethod.Tab));
        }

        public void RefreshButtons()
        {
            var view = owner.editor.TextArea.TextView;
            if (!view.VisualLinesValid) { return; }
            var size = Math.Min(19, view.DefaultLineHeight);
            var viewportHeight = ((IScrollable)view).Viewport.Height;
            var visible = new HashSet<DocumentLine>();
            var brush = Application.Current?.ActualThemeVariant == ThemeVariant.Dark ? Brushes.LightSteelBlue : Brushes.SteelBlue;
            foreach (var visual in view.VisualLines)
            {
                var line = visual.FirstDocumentLine;
                if (!messageNumbers.TryGetValue(line, out var number)) { continue; }
                var top = visual.VisualTop - view.VerticalOffset;
                // A clipped header still needs its button, including tiny negative
                // positions from fractional font metrics at the end of the log.
                // Use the button's bounds so a wrapped body alone adds no tab stop.
                if (top + size <= 0 || top >= viewportHeight) { continue; }
                visible.Add(line);
                if (!buttons.TryGetValue(line, out var button))
                {
                    button = new Button
                    {
                        MinWidth = 0,
                        MinHeight = 0,
                        Padding = new Thickness(0),
                        CornerRadius = new CornerRadius(2),
                        BorderThickness = new Thickness(1),
                        FontSize = 12,
                        Background = Brushes.Transparent,
                        Cursor = new Cursor(StandardCursorType.Arrow)
                    };
                    button.Click += (_, _) => { if (!line.IsDeleted) { owner.ExpandMessageAtOffset(line.Offset); } };
                    // TextEditor forwards bubbled focus events to the transcript.
                    button.GotFocus += (_, args) => args.Handled = true;
                    Children.Add(button);
                    buttons.Add(line, button);
                }
                var expanded = owner.expandedLine == line;
                button.Content = expanded ? "−" : "+";
                button.Width = button.Height = size;
                button.TabIndex = line.LineNumber;
                button.Foreground = button.BorderBrush = brush;
                var direction = owner.document!.GetCharAt(line.Offset) == '-' ? "sent" : "received";
                AutomationProperties.SetName(button, $"{(expanded ? "Collapse" : "Expand")} {direction} message {number}");
                SetLeft(button, (Width - button.Width) / 2);
                SetTop(button, top);
            }
            var restoreFocus = false;
            foreach (var line in buttons.Keys.Where(line => !visible.Contains(line)).ToArray())
            {
                restoreFocus |= buttons[line].IsFocused;
                Children.Remove(buttons[line]);
                buttons.Remove(line);
            }
            if (restoreFocus) { owner.RestoreMessageFocus(); }
        }
    }
}
