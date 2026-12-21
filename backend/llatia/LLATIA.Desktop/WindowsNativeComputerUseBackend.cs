using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Automation;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using LLATIA.Agent.ComputerUse;

namespace LLATIA.Desktop;

internal sealed class WindowsNativeComputerUseBackend : IComputerUseBackend
{
    private const int MaxCaptureDimension = 4096;
    private const long MaxCapturePixels = 8_500_000;
    private const int MaxElements = 100;
    private const uint GaRoot = 2;
    private const uint InputMouse = 0;
    private const uint InputKeyboard = 1;
    private const uint MouseEventLeftDown = 0x0002;
    private const uint MouseEventLeftUp = 0x0004;
    private const uint MouseEventRightDown = 0x0008;
    private const uint MouseEventRightUp = 0x0010;
    private const uint MouseEventMiddleDown = 0x0020;
    private const uint MouseEventMiddleUp = 0x0040;
    private const uint MouseEventWheel = 0x0800;
    private const uint MouseEventHorizontalWheel = 0x1000;
    private const uint KeyEventKeyUp = 0x0002;
    private const uint KeyEventUnicode = 0x0004;

    private readonly object _gate = new();
    private readonly byte[] _tokenKey = RandomNumberGenerator.GetBytes(32);
    private readonly Dictionary<string, NativeWindow> _windows = new(StringComparer.Ordinal);
    private readonly Dictionary<string, NativeElement> _elements = new(StringComparer.Ordinal);
    private long _stopGeneration;
    private bool _disposed;

    public Task<ComputerUseBackendCapabilities> GetCapabilitiesAsync(
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var interactive = Environment.UserInteractive && GetShellWindow() != IntPtr.Zero;
        return Task.FromResult(new ComputerUseBackendCapabilities(
            "LLATIA Windows Native",
            "windows",
            OperatingSystem.IsWindows(),
            interactive,
            true,
            true,
            true,
            true,
            true,
            "PrintWindow/DWM (memory-only)",
            "Windows UI Automation 3",
            "UIA patterns + window-scoped Win32 messages + consented foreground SendInput",
            interactive
                ? "Ready. Mutations remain unavailable to the model until Computer Use is explicitly enabled."
                : "Windows is not attached to an interactive desktop session.",
            SupportsForegroundInput: interactive));
    }

    public Task<IReadOnlyList<ComputerUseWindow>> ListWindowsAsync(
        CancellationToken cancellationToken = default) =>
        Task.Run<IReadOnlyList<ComputerUseWindow>>(
            () => EnumerateWindows(cancellationToken),
            cancellationToken);

    public Task<ComputerUseObservation> CaptureAsync(
        string windowId,
        ComputerUseCaptureMode mode,
        CancellationToken cancellationToken = default) =>
        Task.Run(() => CaptureCore(windowId, mode, cancellationToken), cancellationToken);

    public Task<ComputerUseBackendResult> ExecuteAsync(
        ComputerUseBackendAction action,
        CancellationToken cancellationToken = default) =>
        Task.Run(() => ExecuteCore(action, cancellationToken), cancellationToken);

    public void EmergencyStop() => Interlocked.Increment(ref _stopGeneration);

    public ValueTask DisposeAsync()
    {
        _disposed = true;
        EmergencyStop();
        lock (_gate)
        {
            _windows.Clear();
            _elements.Clear();
        }

        return ValueTask.CompletedTask;
    }

    private IReadOnlyList<ComputerUseWindow> EnumerateWindows(CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        var discovered = new List<NativeWindow>();
        EnumWindows((handle, _) =>
        {
            if (cancellationToken.IsCancellationRequested)
            {
                return false;
            }

            if (TryDescribeWindow(handle, out var window))
            {
                discovered.Add(window);
            }

            return true;
        }, IntPtr.Zero);
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            _windows.Clear();
            foreach (var window in discovered)
            {
                _windows[window.Public.Id] = window;
            }
        }

        return discovered
            .Select(window => window.Public)
            .OrderBy(window => window.Application, StringComparer.OrdinalIgnoreCase)
            .ThenBy(window => window.Title, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private ComputerUseObservation CaptureCore(
        string windowId,
        ComputerUseCaptureMode mode,
        CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();
        var window = ResolveWindow(windowId);
        var bounds = ReadWindowBounds(window.Handle);
        if (bounds.IsEmpty
            || bounds.Width > MaxCaptureDimension
            || bounds.Height > MaxCaptureDimension
            || (long)bounds.Width * bounds.Height > MaxCapturePixels)
        {
            throw new InvalidOperationException("The selected window has an invalid or unsafe capture size.");
        }

        var observationId = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
        var elements = ReadElements(window, observationId, bounds, cancellationToken);
        var frame = mode == ComputerUseCaptureMode.Accessibility
            ? null
            : CaptureWindow(window.Handle, bounds, cancellationToken);
        return new ComputerUseObservation(
            observationId,
            window.Public.Id,
            window.Public.Application,
            ReadWindowTitle(window.Handle),
            bounds,
            DateTimeOffset.UtcNow,
            mode,
            elements,
            frame);
    }

    private ComputerUseBackendResult ExecuteCore(
        ComputerUseBackendAction action,
        CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(action);
        cancellationToken.ThrowIfCancellationRequested();
        var generation = Interlocked.Read(ref _stopGeneration);
        var window = ResolveWindow(action.WindowId, requireStableDescriptor: true);
        var inputBefore = ReadLastInputTick();

        try
        {
            var foregroundInput = action.DeliveryMode == ComputerUseDeliveryMode.Foreground
                                  && action.Kind is not ComputerUseActionKind.FocusWindow;
            var succeeded = foregroundInput
                ? ExecuteForeground(window, action, generation, cancellationToken)
                : action.Kind switch
            {
                ComputerUseActionKind.FocusWindow => FocusWindowScoped(window.Handle, generation, cancellationToken),
                ComputerUseActionKind.Click => Click(window, action, 1, ComputerUseMouseButton.Left, generation, cancellationToken),
                ComputerUseActionKind.DoubleClick => Click(window, action, 2, ComputerUseMouseButton.Left, generation, cancellationToken),
                ComputerUseActionKind.RightClick => Click(window, action, 1, ComputerUseMouseButton.Right, generation, cancellationToken),
                ComputerUseActionKind.MiddleClick => Click(window, action, 1, ComputerUseMouseButton.Middle, generation, cancellationToken),
                ComputerUseActionKind.Drag => Drag(window, action, generation, cancellationToken),
                ComputerUseActionKind.Scroll => Scroll(window, action, generation, cancellationToken),
                ComputerUseActionKind.TypeText => TypeText(window, action, generation, cancellationToken),
                ComputerUseActionKind.KeyPress => KeyPress(window, action, generation, cancellationToken),
                ComputerUseActionKind.SetValue => SetValue(action, generation, cancellationToken),
                _ => false,
            };
            var interrupted = generation != Interlocked.Read(ref _stopGeneration)
                              || (!foregroundInput && UserInputChanged(inputBefore));
            var verified = action.Kind switch
            {
                ComputerUseActionKind.FocusWindow => succeeded && GetForegroundWindow() == window.Handle,
                ComputerUseActionKind.SetValue or ComputerUseActionKind.TypeText =>
                    succeeded && IsElementValue(action.ElementToken, action.Text),
                _ => false,
            };
            var effect = interrupted
                ? ComputerUseEffects.SuspectedNoop
                : verified == true
                    ? ComputerUseEffects.Confirmed
                    : succeeded
                        ? ComputerUseEffects.Unverifiable
                        : ComputerUseEffects.SuspectedNoop;
            var escalation = !interrupted && !succeeded
                ? EscalationFor(action)
                : null;
            return new ComputerUseBackendResult(
                succeeded && !interrupted,
                interrupted
                    ? "User input or Emergency Stop interrupted the operation; its outcome is unknown. Capture again before continuing."
                    : succeeded
                        ? verified == true
                            ? "The scoped desktop operation completed and its effect was read back."
                            : "The scoped desktop operation was delivered, but its effect is not yet verified. Inspect the refreshed observation."
                        : "The target did not accept the scoped desktop operation. Follow the structured escalation hint instead of repeating it.",
                IsWindow(window.Handle),
                interrupted,
                Verified: verified,
                Effect: effect,
                Escalation: escalation,
                Path: foregroundInput ? "win32_sendinput_foreground" : BackgroundPath(action),
                Degraded: null,
                Code: !succeeded
                    ? action.DeliveryMode == ComputerUseDeliveryMode.Background
                        ? "background_unavailable"
                        : "foreground_unavailable"
                    : null,
                DeliveryMode: action.DeliveryMode);
        }
        catch (ElementNotAvailableException)
        {
            return new ComputerUseBackendResult(
                false,
                "The accessibility element is no longer available. Capture again before retrying.",
                IsWindow(window.Handle),
                Verified: false,
                Effect: ComputerUseEffects.SuspectedNoop,
                Escalation: EscalationFor(action),
                Path: action.DeliveryMode == ComputerUseDeliveryMode.Foreground
                    ? "win32_sendinput_foreground"
                    : BackgroundPath(action),
                Code: "stale_element",
                DeliveryMode: action.DeliveryMode);
        }
    }

    private bool ExecuteForeground(
        NativeWindow window,
        ComputerUseBackendAction action,
        long generation,
        CancellationToken cancellationToken)
    {
        if (!Environment.UserInteractive || GetShellWindow() == IntPtr.Zero)
        {
            return false;
        }

        CheckActionStillActive(generation, cancellationToken);
        var previousForeground = GetForegroundWindow();
        var restoreCursor = GetCursorPos(out var previousCursor);
        if (!FocusWindow(window.Handle))
        {
            return false;
        }

        try
        {
            CheckActionStillActive(generation, cancellationToken);
            return action.Kind switch
            {
                ComputerUseActionKind.Click => ForegroundClick(
                    window, action, 1, ComputerUseMouseButton.Left, generation, cancellationToken),
                ComputerUseActionKind.DoubleClick => ForegroundClick(
                    window, action, 2, ComputerUseMouseButton.Left, generation, cancellationToken),
                ComputerUseActionKind.RightClick => ForegroundClick(
                    window, action, 1, ComputerUseMouseButton.Right, generation, cancellationToken),
                ComputerUseActionKind.MiddleClick => ForegroundClick(
                    window, action, 1, ComputerUseMouseButton.Middle, generation, cancellationToken),
                ComputerUseActionKind.Drag => ForegroundDrag(window, action, generation, cancellationToken),
                ComputerUseActionKind.Scroll => ForegroundScroll(window, action, generation, cancellationToken),
                ComputerUseActionKind.TypeText => ForegroundTypeText(action, generation, cancellationToken),
                ComputerUseActionKind.KeyPress => ForegroundKeyPress(action, generation, cancellationToken),
                _ => false,
            };
        }
        finally
        {
            if (restoreCursor)
            {
                _ = SetCursorPos(previousCursor.X, previousCursor.Y);
            }

            if (!action.BringToFront
                && previousForeground != IntPtr.Zero
                && previousForeground != window.Handle
                && IsWindow(previousForeground))
            {
                _ = SetForegroundWindow(previousForeground);
            }
        }
    }

    private bool ForegroundClick(
        NativeWindow window,
        ComputerUseBackendAction action,
        int count,
        ComputerUseMouseButton button,
        long generation,
        CancellationToken cancellationToken)
    {
        var point = ResolvePoint(window, action.ElementToken, action.Coordinate);
        if (!SetCursorPos(point.X, point.Y))
        {
            return false;
        }

        var (down, up) = button switch
        {
            ComputerUseMouseButton.Right => (MouseEventRightDown, MouseEventRightUp),
            ComputerUseMouseButton.Middle => (MouseEventMiddleDown, MouseEventMiddleUp),
            _ => (MouseEventLeftDown, MouseEventLeftUp),
        };
        for (var index = 0; index < count; index++)
        {
            CheckActionStillActive(generation, cancellationToken);
            if (!SendMouseInput(down) || !SendMouseInput(up))
            {
                return false;
            }
        }

        return true;
    }

    private bool ForegroundDrag(
        NativeWindow window,
        ComputerUseBackendAction action,
        long generation,
        CancellationToken cancellationToken)
    {
        var start = ResolvePoint(window, action.ElementToken, action.Coordinate);
        var end = ResolvePoint(window, action.EndElementToken, action.EndCoordinate);
        if (!SetCursorPos(start.X, start.Y) || !SendMouseInput(MouseEventLeftDown))
        {
            return false;
        }

        var released = false;
        try
        {
            for (var step = 1; step <= 8; step++)
            {
                CheckActionStillActive(generation, cancellationToken);
                if (!SetCursorPos(
                        start.X + ((end.X - start.X) * step / 8),
                        start.Y + ((end.Y - start.Y) * step / 8)))
                {
                    return false;
                }
            }

            released = SendMouseInput(MouseEventLeftUp);
            return released;
        }
        finally
        {
            if (!released)
            {
                _ = SendMouseInput(MouseEventLeftUp);
            }
        }
    }

    private bool ForegroundScroll(
        NativeWindow window,
        ComputerUseBackendAction action,
        long generation,
        CancellationToken cancellationToken)
    {
        CheckActionStillActive(generation, cancellationToken);
        var point = ResolvePoint(window, action.ElementToken, action.Coordinate);
        if (!SetCursorPos(point.X, point.Y))
        {
            return false;
        }

        var amount = Math.Clamp(action.ScrollAmount, 1, 10) * 120;
        var direction = (action.ScrollDirection ?? "down").Trim().ToLowerInvariant();
        var horizontal = direction is "left" or "right";
        var delta = direction is "up" or "right" ? amount : -amount;
        return SendMouseInput(
            horizontal ? MouseEventHorizontalWheel : MouseEventWheel,
            unchecked((uint)delta));
    }

    private bool ForegroundTypeText(
        ComputerUseBackendAction action,
        long generation,
        CancellationToken cancellationToken)
    {
        if (action.Text is not { Length: > 0 } text)
        {
            return false;
        }

        if (action.ElementToken is { Length: > 0 } token)
        {
            ResolveElement(token).Element.SetFocus();
        }

        foreach (var character in text)
        {
            CheckActionStillActive(generation, cancellationToken);
            if (!SendUnicodeInput(character))
            {
                return false;
            }
        }

        return true;
    }

    private bool ForegroundKeyPress(
        ComputerUseBackendAction action,
        long generation,
        CancellationToken cancellationToken)
    {
        if (!TryParseKeyChord(action.Keys, out var chord))
        {
            return false;
        }

        if (action.ElementToken is { Length: > 0 } token)
        {
            ResolveElement(token).Element.SetFocus();
        }

        var pressedModifiers = new List<uint>();
        try
        {
            foreach (var modifier in chord.Modifiers)
            {
                CheckActionStillActive(generation, cancellationToken);
                if (!SendVirtualKeyInput(modifier, keyUp: false))
                {
                    return false;
                }
                pressedModifiers.Add(modifier);
            }

            CheckActionStillActive(generation, cancellationToken);
            return SendVirtualKeyInput(chord.Key, keyUp: false)
                   && SendVirtualKeyInput(chord.Key, keyUp: true);
        }
        finally
        {
            for (var index = pressedModifiers.Count - 1; index >= 0; index--)
            {
                _ = SendVirtualKeyInput(pressedModifiers[index], keyUp: true);
            }
        }
    }

    private static ComputerUseEscalation? EscalationFor(ComputerUseBackendAction action)
    {
        if (action.DeliveryMode == ComputerUseDeliveryMode.Foreground
            || action.Kind is ComputerUseActionKind.FocusWindow or ComputerUseActionKind.SetValue)
        {
            return null;
        }

        if (action.ElementToken is { Length: > 0 }
            && action.Kind is ComputerUseActionKind.Click
                or ComputerUseActionKind.DoubleClick
                or ComputerUseActionKind.RightClick
                or ComputerUseActionKind.MiddleClick
                or ComputerUseActionKind.Drag
                or ComputerUseActionKind.Scroll)
        {
            return new ComputerUseEscalation(
                ComputerUseEscalationTargets.Pixel,
                "Element-addressed background delivery did not land; re-capture and retry with a screenshot coordinate.");
        }

        return new ComputerUseEscalation(
            ComputerUseEscalationTargets.Foreground,
            "Background delivery did not land; request the same action with delivery_mode=foreground after user approval.");
    }

    private static string BackgroundPath(ComputerUseBackendAction action) => action.Kind switch
    {
        ComputerUseActionKind.FocusWindow => "set_foreground_window",
        ComputerUseActionKind.SetValue => "uia_value",
        ComputerUseActionKind.Click or ComputerUseActionKind.DoubleClick => "uia_or_win32_message",
        ComputerUseActionKind.TypeText => "uia_value_or_win32_message",
        _ => "win32_message_background",
    };

    private bool Click(
        NativeWindow window,
        ComputerUseBackendAction action,
        int count,
        ComputerUseMouseButton button,
        long generation,
        CancellationToken cancellationToken)
    {
        if (action.ElementToken is { Length: > 0 }
            && button == ComputerUseMouseButton.Left
            && TryInvokeElement(action.ElementToken, count, generation, cancellationToken))
        {
            return true;
        }

        var point = ResolvePoint(window, action.ElementToken, action.Coordinate);
        var target = ResolvePointTarget(window.Handle, point);
        var local = point;
        if (!ScreenToClient(target, ref local))
        {
            return false;
        }

        var (down, up, flag) = button switch
        {
            ComputerUseMouseButton.Right => (0x0204u, 0x0205u, 0x0002u),
            ComputerUseMouseButton.Middle => (0x0207u, 0x0208u, 0x0010u),
            _ => (0x0201u, 0x0202u, 0x0001u),
        };
        for (var index = 0; index < count; index++)
        {
            CheckActionStillActive(generation, cancellationToken);
            _ = PostMessage(target, down, (UIntPtr)flag, PackPoint(local));
            _ = PostMessage(target, up, UIntPtr.Zero, PackPoint(local));
        }

        return true;
    }

    private bool Drag(
        NativeWindow window,
        ComputerUseBackendAction action,
        long generation,
        CancellationToken cancellationToken)
    {
        var start = ResolvePoint(window, action.ElementToken, action.Coordinate);
        var end = ResolvePoint(window, action.EndElementToken, action.EndCoordinate);
        var target = ResolvePointTarget(window.Handle, start);
        var localStart = start;
        var localEnd = end;
        if (!ScreenToClient(target, ref localStart) || !ScreenToClient(target, ref localEnd))
        {
            return false;
        }

        _ = PostMessage(target, 0x0201, (UIntPtr)0x0001u, PackPoint(localStart));
        try
        {
            for (var step = 1; step <= 8; step++)
            {
                CheckActionStillActive(generation, cancellationToken);
                var point = new NativePoint(
                    localStart.X + ((localEnd.X - localStart.X) * step / 8),
                    localStart.Y + ((localEnd.Y - localStart.Y) * step / 8));
                _ = PostMessage(target, 0x0200, (UIntPtr)0x0001u, PackPoint(point));
            }

            return true;
        }
        finally
        {
            _ = PostMessage(target, 0x0202, UIntPtr.Zero, PackPoint(localEnd));
        }
    }

    private bool Scroll(
        NativeWindow window,
        ComputerUseBackendAction action,
        long generation,
        CancellationToken cancellationToken)
    {
        CheckActionStillActive(generation, cancellationToken);
        var point = ResolvePoint(window, action.ElementToken, action.Coordinate);
        var target = ResolvePointTarget(window.Handle, point);
        var amount = Math.Clamp(action.ScrollAmount, 1, 10) * 120;
        var direction = (action.ScrollDirection ?? "down").Trim().ToLowerInvariant();
        var horizontal = direction is "left" or "right";
        var delta = direction is "up" or "right" ? amount : -amount;
        return PostMessage(
            target,
            horizontal ? 0x020Eu : 0x020Au,
            (UIntPtr)(uint)(delta << 16),
            PackPoint(point));
    }

    private bool TypeText(
        NativeWindow window,
        ComputerUseBackendAction action,
        long generation,
        CancellationToken cancellationToken)
    {
        if (action.Text is not { Length: > 0 } text)
        {
            return false;
        }

        CheckActionStillActive(generation, cancellationToken);
        if (action.ElementToken is { Length: > 0 } && TrySetElementValue(action.ElementToken, text))
        {
            CheckActionStillActive(generation, cancellationToken);
            return true;
        }

        var target = ResolveKeyboardTarget(window.Handle);
        foreach (var character in text)
        {
            CheckActionStillActive(generation, cancellationToken);
            if (!PostMessage(target, 0x0102, (UIntPtr)character, IntPtr.Zero)) return false;
        }

        return true;
    }

    private bool KeyPress(
        NativeWindow window,
        ComputerUseBackendAction action,
        long generation,
        CancellationToken cancellationToken)
    {
        if (!TryParseKeyChord(action.Keys, out var chord))
        {
            return false;
        }

        CheckActionStillActive(generation, cancellationToken);
        if (action.ElementToken is { Length: > 0 })
        {
            ResolveElement(action.ElementToken).Element.SetFocus();
        }
        var target = ResolveKeyboardTarget(window.Handle);
        var pressedModifiers = new List<uint>();
        try
        {
            foreach (var modifier in chord.Modifiers)
            {
                CheckActionStillActive(generation, cancellationToken);
                _ = PostMessage(target, 0x0100, (UIntPtr)modifier, IntPtr.Zero);
                pressedModifiers.Add(modifier);
            }

            CheckActionStillActive(generation, cancellationToken);
            _ = PostMessage(target, 0x0100, (UIntPtr)chord.Key, IntPtr.Zero);
            _ = PostMessage(target, 0x0101, (UIntPtr)chord.Key, IntPtr.Zero);
            return true;
        }
        finally
        {
            for (var index = pressedModifiers.Count - 1; index >= 0; index--)
            {
                _ = PostMessage(target, 0x0101, (UIntPtr)pressedModifiers[index], IntPtr.Zero);
            }
        }
    }

    private bool SetValue(
        ComputerUseBackendAction action,
        long generation,
        CancellationToken cancellationToken)
    {
        CheckActionStillActive(generation, cancellationToken);
        var changed = action.ElementToken is { Length: > 0 }
                      && action.Text is not null
                      && TrySetElementValue(action.ElementToken, action.Text);
        CheckActionStillActive(generation, cancellationToken);
        return changed;
    }

    private IReadOnlyList<ComputerUseElement> ReadElements(
        NativeWindow window,
        string observationId,
        ComputerUseBounds windowBounds,
        CancellationToken cancellationToken)
    {
        var results = new List<ComputerUseElement>();
        var native = new List<NativeElement>();
        AutomationElement? root;
        try
        {
            root = AutomationElement.FromHandle(window.Handle);
        }
        catch
        {
            return results;
        }

        if (root is null)
        {
            return results;
        }

        var walker = TreeWalker.ControlViewWalker;
        var queue = new Queue<(AutomationElement Element, int Depth)>();
        EnqueueChild(walker, root, queue, 0);
        while (queue.Count > 0 && results.Count < MaxElements)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (element, depth) = queue.Dequeue();
            try
            {
                var current = element.Current;
                var rectangle = current.BoundingRectangle;
                if (!current.IsPassword
                    && !rectangle.IsEmpty
                    && rectangle.Width > 0
                    && rectangle.Height > 0
                    && rectangle.Right > windowBounds.X
                    && rectangle.Bottom > windowBounds.Y
                    && rectangle.Left < windowBounds.X + windowBounds.Width
                    && rectangle.Top < windowBounds.Y + windowBounds.Height)
                {
                    var index = results.Count + 1;
                    var token = Token("element", $"{observationId}|{index}|{current.AutomationId}|{rectangle.Left:R}|{rectangle.Top:R}");
                    string? value = null;
                    if (element.TryGetCurrentPattern(ValuePattern.Pattern, out var valuePattern)
                        && valuePattern is ValuePattern typedValue
                        && !typedValue.Current.IsReadOnly)
                    {
                        value = typedValue.Current.Value;
                    }

                    var item = new ComputerUseElement(
                        index,
                        token,
                        current.ControlType?.ProgrammaticName.Replace("ControlType.", string.Empty, StringComparison.Ordinal) ?? "Element",
                        Limit(current.Name, 180),
                        new ComputerUseBounds(
                            (int)Math.Round(rectangle.Left) - windowBounds.X,
                            (int)Math.Round(rectangle.Top) - windowBounds.Y,
                            (int)Math.Round(rectangle.Width),
                            (int)Math.Round(rectangle.Height)),
                        current.IsEnabled,
                        current.IsKeyboardFocusable,
                        Limit(current.AutomationId, 120),
                        Limit(value, 256));
                    results.Add(item);
                    native.Add(new NativeElement(token, observationId, window.Public.Id, element, item.Bounds));
                }

                if (depth < 12)
                {
                    EnqueueChild(walker, element, queue, depth + 1);
                }

                EnqueueSibling(walker, element, queue, depth);
            }
            catch (ElementNotAvailableException)
            {
            }
        }

        lock (_gate)
        {
            _elements.Clear();
            foreach (var item in native)
            {
                _elements[item.Token] = item;
            }
        }

        return results;
    }

    private ComputerUseFrame CaptureWindow(
        IntPtr handle,
        ComputerUseBounds bounds,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var screenDc = GetDC(IntPtr.Zero);
        var memoryDc = screenDc == IntPtr.Zero ? IntPtr.Zero : CreateCompatibleDC(screenDc);
        if (screenDc == IntPtr.Zero || memoryDc == IntPtr.Zero)
        {
            if (screenDc != IntPtr.Zero) _ = ReleaseDC(IntPtr.Zero, screenDc);
            throw new InvalidOperationException("Unable to create an in-memory capture context.");
        }

        var info = new BitmapInfo
        {
            Header = new BitmapInfoHeader
            {
                Size = (uint)Marshal.SizeOf<BitmapInfoHeader>(),
                Width = bounds.Width,
                Height = -bounds.Height,
                Planes = 1,
                BitCount = 32,
            },
        };
        var bitmap = CreateDIBSection(screenDc, ref info, 0, out var pixels, IntPtr.Zero, 0);
        if (bitmap == IntPtr.Zero || pixels == IntPtr.Zero)
        {
            _ = DeleteDC(memoryDc);
            _ = ReleaseDC(IntPtr.Zero, screenDc);
            throw new InvalidOperationException("Unable to allocate the in-memory capture surface.");
        }

        var previous = SelectObject(memoryDc, bitmap);
        try
        {
            var captured = PrintWindow(handle, memoryDc, 2);
            if (!captured && !IsIconic(handle))
            {
                captured = BitBlt(memoryDc, 0, 0, bounds.Width, bounds.Height,
                    screenDc, bounds.X, bounds.Y, 0x00CC0020 | 0x40000000);
            }

            if (!captured)
            {
                throw new InvalidOperationException("The selected window refused a scoped capture.");
            }

            cancellationToken.ThrowIfCancellationRequested();
            var bgra = new byte[checked(bounds.Width * bounds.Height * 4)];
            Marshal.Copy(pixels, bgra, 0, bgra.Length);
            var image = BitmapSource.Create(
                bounds.Width, bounds.Height, 96, 96, PixelFormats.Bgra32, null, bgra, bounds.Width * 4);
            image.Freeze();
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(image));
            using var stream = new MemoryStream();
            encoder.Save(stream);
            return new ComputerUseFrame(stream.ToArray(), "image/png", bounds.Width, bounds.Height);
        }
        finally
        {
            _ = SelectObject(memoryDc, previous);
            _ = DeleteObject(bitmap);
            _ = DeleteDC(memoryDc);
            _ = ReleaseDC(IntPtr.Zero, screenDc);
        }
    }

    private bool TryDescribeWindow(IntPtr handle, out NativeWindow window)
    {
        window = default!;
        if (!IsWindowVisible(handle) || handle == GetShellWindow() || IsCloaked(handle)) return false;
        _ = GetWindowThreadProcessId(handle, out var processId);
        if (processId == 0 || processId == Environment.ProcessId) return false;
        if (IsElevatedProcess(processId)) return false;
        var title = ReadWindowTitle(handle);
        if (title.Length == 0) return false;

        string application;
        long processStarted;
        try
        {
            using var process = Process.GetProcessById(checked((int)processId));
            application = process.ProcessName;
            processStarted = process.StartTime.ToUniversalTime().Ticks;
        }
        catch
        {
            return false;
        }

        var bounds = ReadWindowBounds(handle);
        if (bounds.IsEmpty) return false;
        var id = Token("window", $"{handle.ToInt64():x}|{processStarted}");
        var descriptor = new ComputerUseWindow(
            id, Limit(application, 96), Limit(title, 240), bounds, IsIconic(handle), !IsIconic(handle));
        window = new NativeWindow(handle, processId, processStarted, descriptor);
        return true;
    }

    private NativeWindow ResolveWindow(string id, bool requireStableDescriptor = false)
    {
        if (string.IsNullOrWhiteSpace(id)) throw new ArgumentException("A window id is required.", nameof(id));
        NativeWindow? window;
        lock (_gate) _windows.TryGetValue(id, out window);
        if (window is null || !IsWindow(window.Handle))
            throw new KeyNotFoundException("The selected window is missing or stale. List windows again.");
        _ = GetWindowThreadProcessId(window.Handle, out var currentProcessId);
        if (currentProcessId != window.ProcessId)
            throw new KeyNotFoundException("The selected window identity is stale. List windows again.");
        try
        {
            using var process = Process.GetProcessById(checked((int)currentProcessId));
            if (process.StartTime.ToUniversalTime().Ticks != window.ProcessStarted)
                throw new KeyNotFoundException("The selected process identity is stale. List windows again.");
        }
        catch (ArgumentException)
        {
            throw new KeyNotFoundException("The selected process is no longer available. List windows again.");
        }

        if (requireStableDescriptor
            && (ReadWindowBounds(window.Handle) != window.Public.Bounds
                || !string.Equals(ReadWindowTitle(window.Handle), window.Public.Title, StringComparison.Ordinal)))
        {
            throw new KeyNotFoundException(
                "The selected window changed title or bounds. Capture/list again before acting.");
        }
        return window;
    }

    private NativeElement ResolveElement(string token)
    {
        lock (_gate)
        {
            if (_elements.TryGetValue(token, out var native)) return native;
        }

        throw new KeyNotFoundException("The element token is missing or stale. Capture again before acting.");
    }

    private NativePoint ResolvePoint(NativeWindow window, string? elementToken, ComputerUsePoint? coordinate)
    {
        var bounds = ReadWindowBounds(window.Handle);
        ComputerUsePoint relative;
        if (!string.IsNullOrWhiteSpace(elementToken))
        {
            var element = ResolveElement(elementToken);
            if (element.WindowId != window.Public.Id)
                throw new InvalidOperationException("The element belongs to a different window.");
            relative = element.Bounds.Center;
        }
        else if (coordinate is { } requested)
        {
            relative = requested;
        }
        else
        {
            throw new ArgumentException("This action requires a fresh element token or window-relative coordinate.");
        }

        if (!new ComputerUseBounds(0, 0, bounds.Width, bounds.Height).Contains(relative))
            throw new InvalidOperationException("The requested coordinate is outside the approved window.");
        return new NativePoint(bounds.X + relative.X, bounds.Y + relative.Y);
    }

    private IntPtr ResolvePointTarget(IntPtr root, NativePoint point)
    {
        var target = WindowFromPoint(point);
        return target != IntPtr.Zero && GetAncestor(target, GaRoot) == root ? target : root;
    }

    private IntPtr ResolveKeyboardTarget(IntPtr root)
    {
        var threadId = GetWindowThreadProcessId(root, out _);
        var info = new GuiThreadInfo { Size = Marshal.SizeOf<GuiThreadInfo>() };
        return GetGUIThreadInfo(threadId, ref info)
               && info.Focus != IntPtr.Zero
               && GetAncestor(info.Focus, GaRoot) == root
            ? info.Focus
            : root;
    }

    private bool TryInvokeElement(
        string token,
        int count,
        long generation,
        CancellationToken cancellationToken)
    {
        var element = ResolveElement(token).Element;
        if (!element.TryGetCurrentPattern(InvokePattern.Pattern, out var pattern) || pattern is not InvokePattern invoke)
            return false;
        for (var index = 0; index < count; index++)
        {
            CheckActionStillActive(generation, cancellationToken);
            invoke.Invoke();
        }
        CheckActionStillActive(generation, cancellationToken);
        return true;
    }

    private bool TrySetElementValue(string token, string value)
    {
        var element = ResolveElement(token).Element;
        if (!element.TryGetCurrentPattern(ValuePattern.Pattern, out var pattern)
            || pattern is not ValuePattern typed || typed.Current.IsReadOnly) return false;
        typed.SetValue(value);
        return true;
    }

    private bool IsElementValue(string? token, string? expected)
    {
        if (string.IsNullOrWhiteSpace(token) || expected is null)
        {
            return false;
        }

        var element = ResolveElement(token).Element;
        return element.TryGetCurrentPattern(ValuePattern.Pattern, out var pattern)
               && pattern is ValuePattern typed
               && string.Equals(typed.Current.Value, expected, StringComparison.Ordinal);
    }

    private static bool FocusWindow(IntPtr handle)
    {
        if (IsIconic(handle)) _ = ShowWindow(handle, 9);
        return SetForegroundWindow(handle);
    }

    private bool FocusWindowScoped(IntPtr handle, long generation, CancellationToken cancellationToken)
    {
        CheckActionStillActive(generation, cancellationToken);
        var focused = FocusWindow(handle);
        CheckActionStillActive(generation, cancellationToken);
        return focused;
    }

    private static void EnqueueChild(TreeWalker walker, AutomationElement parent,
        Queue<(AutomationElement Element, int Depth)> queue, int depth)
    {
        try
        {
            if (walker.GetFirstChild(parent) is { } child) queue.Enqueue((child, depth));
        }
        catch (ElementNotAvailableException) { }
    }

    private static void EnqueueSibling(TreeWalker walker, AutomationElement element,
        Queue<(AutomationElement Element, int Depth)> queue, int depth)
    {
        try
        {
            if (walker.GetNextSibling(element) is { } sibling) queue.Enqueue((sibling, depth));
        }
        catch (ElementNotAvailableException) { }
    }

    private static ComputerUseBounds ReadWindowBounds(IntPtr handle)
    {
        var hr = DwmGetWindowAttribute(handle, 9, out NativeRect rectangle, Marshal.SizeOf<NativeRect>());
        if (hr != 0 && !GetWindowRect(handle, out rectangle)) return default;
        return new ComputerUseBounds(rectangle.Left, rectangle.Top,
            rectangle.Right - rectangle.Left, rectangle.Bottom - rectangle.Top);
    }

    private static string ReadWindowTitle(IntPtr handle)
    {
        var length = GetWindowTextLength(handle);
        if (length <= 0) return string.Empty;
        var builder = new StringBuilder(Math.Min(length + 1, 2048));
        _ = GetWindowText(handle, builder, builder.Capacity);
        return builder.ToString().Trim();
    }

    private static bool IsCloaked(IntPtr handle) =>
        DwmGetWindowAttribute(handle, 14, out int cloaked, sizeof(int)) == 0 && cloaked != 0;

    private static bool IsElevatedProcess(uint processId)
    {
        const uint processQueryLimitedInformation = 0x1000;
        const uint tokenQuery = 0x0008;
        const int tokenElevationClass = 20;
        var process = OpenProcess(processQueryLimitedInformation, false, processId);
        if (process == IntPtr.Zero) return true;
        try
        {
            if (!OpenProcessToken(process, tokenQuery, out var token) || token == IntPtr.Zero) return true;
            try
            {
                return !GetTokenInformation(
                           token,
                           tokenElevationClass,
                           out var elevation,
                           Marshal.SizeOf<TokenElevation>(),
                           out _)
                       || elevation.IsElevated != 0;
            }
            finally
            {
                _ = CloseHandle(token);
            }
        }
        finally
        {
            _ = CloseHandle(process);
        }
    }

    private string Token(string kind, string value)
    {
        using var hmac = new HMACSHA256(_tokenKey);
        return Convert.ToHexString(hmac.ComputeHash(Encoding.UTF8.GetBytes($"{kind}|{value}")), 0, 16)
            .ToLowerInvariant();
    }

    private static string Limit(string? value, int maximum)
    {
        var normalized = (value ?? string.Empty).Replace('\r', ' ').Replace('\n', ' ').Trim();
        return normalized.Length <= maximum ? normalized : normalized[..maximum];
    }

    private static uint ReadLastInputTick()
    {
        var info = new LastInputInfo { Size = (uint)Marshal.SizeOf<LastInputInfo>() };
        return GetLastInputInfo(ref info) ? info.Time : 0;
    }

    private static bool UserInputChanged(uint previous) => previous != 0 && ReadLastInputTick() != previous;

    private void CheckActionStillActive(long generation, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (generation != Interlocked.Read(ref _stopGeneration))
            throw new OperationCanceledException("Computer Use Emergency Stop was activated.", cancellationToken);
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(_disposed, this);

    private static bool TryParseKeyChord(string? value, out KeyChord chord)
    {
        chord = default!;
        var parts = (value ?? string.Empty).Split('+',
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(part => part.ToLowerInvariant()).ToArray();
        if (parts.Length == 0 || parts.Any(part => part is "win" or "windows" or "meta" or "super")) return false;
        var modifiers = new List<uint>();
        foreach (var modifier in parts[..^1])
        {
            var code = modifier switch
            {
                "ctrl" or "control" => 0x11u,
                "shift" => 0x10u,
                "alt" => 0x12u,
                _ => 0u,
            };
            if (code == 0) return false;
            modifiers.Add(code);
        }

        var name = parts[^1];
        uint key = name.Length == 1 && char.IsLetterOrDigit(name[0])
            ? char.ToUpperInvariant(name[0])
            : name switch
            {
                "enter" or "return" => 0x0Du, "escape" or "esc" => 0x1Bu, "tab" => 0x09u,
                "backspace" => 0x08u, "delete" => 0x2Eu, "home" => 0x24u, "end" => 0x23u,
                "pageup" => 0x21u, "pagedown" => 0x22u, "left" => 0x25u, "up" => 0x26u,
                "right" => 0x27u, "down" => 0x28u, _ => 0u,
            };
        if (key == 0 || (modifiers.Contains(0x12u) && key is 0x09u or 0x73u)) return false;
        chord = new KeyChord(modifiers, key);
        return true;
    }

    private static bool SendMouseInput(uint flags, uint data = 0)
    {
        var inputs = new[]
        {
            new NativeInput
            {
                Type = InputMouse,
                Data = new NativeInputUnion
                {
                    Mouse = new NativeMouseInput
                    {
                        MouseData = data,
                        Flags = flags,
                    },
                },
            },
        };
        return SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<NativeInput>()) == (uint)inputs.Length;
    }

    private static bool SendUnicodeInput(char character)
    {
        var inputs = new[]
        {
            new NativeInput
            {
                Type = InputKeyboard,
                Data = new NativeInputUnion
                {
                    Keyboard = new NativeKeyboardInput
                    {
                        Scan = character,
                        Flags = KeyEventUnicode,
                    },
                },
            },
            new NativeInput
            {
                Type = InputKeyboard,
                Data = new NativeInputUnion
                {
                    Keyboard = new NativeKeyboardInput
                    {
                        Scan = character,
                        Flags = KeyEventUnicode | KeyEventKeyUp,
                    },
                },
            },
        };
        return SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<NativeInput>()) == (uint)inputs.Length;
    }

    private static bool SendVirtualKeyInput(uint key, bool keyUp)
    {
        var inputs = new[]
        {
            new NativeInput
            {
                Type = InputKeyboard,
                Data = new NativeInputUnion
                {
                    Keyboard = new NativeKeyboardInput
                    {
                        VirtualKey = (ushort)key,
                        Flags = keyUp ? KeyEventKeyUp : 0,
                    },
                },
            },
        };
        return SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<NativeInput>()) == (uint)inputs.Length;
    }

    private static IntPtr PackPoint(NativePoint point) =>
        (IntPtr)((point.Y & 0xFFFF) << 16 | (point.X & 0xFFFF));

    private sealed record NativeWindow(IntPtr Handle, uint ProcessId, long ProcessStarted, ComputerUseWindow Public);
    private sealed record NativeElement(string Token, string ObservationId, string WindowId,
        AutomationElement Element, ComputerUseBounds Bounds);
    private sealed record KeyChord(IReadOnlyList<uint> Modifiers, uint Key);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public NativePoint(int x, int y) { X = x; Y = y; }
        public int X, Y;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct NativeInput
    {
        public uint Type;
        public NativeInputUnion Data;
    }
    [StructLayout(LayoutKind.Explicit)]
    private struct NativeInputUnion
    {
        [FieldOffset(0)] public NativeMouseInput Mouse;
        [FieldOffset(0)] public NativeKeyboardInput Keyboard;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct NativeMouseInput
    {
        public int X;
        public int Y;
        public uint MouseData;
        public uint Flags;
        public uint Time;
        public UIntPtr ExtraInfo;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct NativeKeyboardInput
    {
        public ushort VirtualKey;
        public ushort Scan;
        public uint Flags;
        public uint Time;
        public UIntPtr ExtraInfo;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfoHeader
    {
        public uint Size; public int Width, Height; public ushort Planes, BitCount;
        public uint Compression, SizeImage; public int XPelsPerMeter, YPelsPerMeter;
        public uint ClrUsed, ClrImportant;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfo { public BitmapInfoHeader Header; public uint Colors; }
    [StructLayout(LayoutKind.Sequential)]
    private struct LastInputInfo { public uint Size, Time; }
    [StructLayout(LayoutKind.Sequential)]
    private struct TokenElevation { public int IsElevated; }
    [StructLayout(LayoutKind.Sequential)]
    private struct GuiThreadInfo
    {
        public int Size, Flags; public IntPtr Active, Focus, Capture, MenuOwner, MoveSize, Caret;
        public NativeRect CaretRect;
    }
    private delegate bool EnumWindowsCallback(IntPtr handle, IntPtr parameter);

    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumWindows(EnumWindowsCallback callback, IntPtr parameter);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool IsWindow(IntPtr handle);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool IsWindowVisible(IntPtr handle);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool IsIconic(IntPtr handle);
    [DllImport("user32.dll")] private static extern IntPtr GetShellWindow();
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr handle, StringBuilder text, int maximum);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowTextLength(IntPtr handle);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr handle, out uint processId);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetWindowRect(IntPtr handle, out NativeRect rectangle);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr handle, int attribute, out NativeRect value, int size);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr handle, int attribute, out int value, int size);
    [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr handle);
    [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr handle, IntPtr dc);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr dc);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateDIBSection(IntPtr dc, ref BitmapInfo info, uint usage, out IntPtr bits, IntPtr section, uint offset);
    [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr dc, IntPtr value);
    [DllImport("gdi32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool DeleteObject(IntPtr value);
    [DllImport("gdi32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool DeleteDC(IntPtr dc);
    [DllImport("gdi32.dll")] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool BitBlt(IntPtr destination, int destinationX, int destinationY, int width, int height,
        IntPtr source, int sourceX, int sourceY, uint operation);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool PrintWindow(IntPtr handle, IntPtr dc, int flags);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool SetForegroundWindow(IntPtr handle);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool ShowWindow(IntPtr handle, int command);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetCursorPos(out NativePoint point);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint inputCount, [In] NativeInput[] inputs, int inputSize);
    [DllImport("user32.dll")] private static extern IntPtr WindowFromPoint(NativePoint point);
    [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr handle, uint flags);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool ScreenToClient(IntPtr handle, ref NativePoint point);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostMessage(IntPtr handle, uint message, UIntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetLastInputInfo(ref LastInputInfo info);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetGUIThreadInfo(uint threadId, ref GuiThreadInfo info);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inheritHandle, uint processId);
    [DllImport("advapi32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenProcessToken(IntPtr process, uint desiredAccess, out IntPtr token);
    [DllImport("advapi32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetTokenInformation(IntPtr token, int informationClass, out TokenElevation information, int length, out int returnLength);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool CloseHandle(IntPtr handle);
}
