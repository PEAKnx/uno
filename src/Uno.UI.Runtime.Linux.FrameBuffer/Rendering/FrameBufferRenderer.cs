using System;
using System.Numerics;
using Windows.Foundation;
using Windows.Graphics.Display;
using Uno.UI.Composition.Drawing;
using Uno.UI.Hosting;
using Uno.UI.Runtime.Linux.FrameBuffer.UI;
using Color = Windows.UI.Color;
using CompositionTarget = Microsoft.UI.Xaml.Media.CompositionTarget;

namespace Uno.UI.Runtime;

internal abstract class FrameBufferRenderer
{
	protected readonly IXamlRootHost _host;
	private readonly float _cursorRadius;
	private readonly Color _cursorColor;
	private readonly bool? _cursorVisible;
	private bool _receivedMouseEvent;

	public readonly record struct MouseIndicatorOptions(bool? ShowMouseCursor, float MouseCursorRadius, System.Drawing.Color MouseCursorColor);

	protected FrameBufferRenderer(IXamlRootHost host, MouseIndicatorOptions mouseIndicatorOptions)
	{
		_host = host;
		_cursorRadius = mouseIndicatorOptions.MouseCursorRadius;
		var c = mouseIndicatorOptions.MouseCursorColor;
		_cursorColor = Color.FromArgb(c.A, c.R, c.G, c.B);
		_cursorVisible = mouseIndicatorOptions.ShowMouseCursor;
		_receivedMouseEvent = FrameBufferPointerInputSource.Instance.ReceivedMouseEvent;
		FrameBufferPointerInputSource.Instance.MouseEventReceived += OnMouseEventReceived;
	}

	private void OnMouseEventReceived()
	{
		FrameBufferPointerInputSource.Instance.MouseEventReceived -= OnMouseEventReceived;
		_receivedMouseEvent = true;
	}

	/// <summary>The neutral render target the backend last composed into (recreated by <see cref="CreateTarget"/> on resize).</summary>
	protected abstract IRenderTarget? CurrentTarget { get; }

	/// <summary>Busy indicator drawn over the frame while it shows (DRM renderer, opt-in).</summary>
	protected DRMBusyIndicator? BusyIndicator { get; set; }

	private ISwapChain? _swapChain;
	// Render thread: the last drawn frame had a host overlay
	private bool _overlayInPresentedFrame;
	private IDrawingFactory? _rendererFactory;

	/// <summary>Wires the negotiated context this renderer drives (its <c>AcquireRenderTarget</c> is routed here).</summary>
	internal void SetSwapChain(ISwapChain swapChain) => _swapChain = swapChain;

	/// <summary>Wires the per-window backend factory installed on the CompositionTarget each frame.</summary>
	internal void SetRenderer(IDrawingFactory renderer) => _rendererFactory = renderer;

	/// <summary>Draws the current content; false if there was nothing new to draw (the presented frame is still current).</summary>
	protected bool Render()
	{
		if (_host.RootElement?.Visual.CompositionTarget is not CompositionTarget ct)
		{
			throw new Exception($"CompositionTarget is not set on the {nameof(IXamlRootHost)} at the point of rendering.");
		}

		using var _ = MakeCurrent();
		// One snapshot per frame: the orientation can change on the UI thread while this frame is being drawn.
		var displayState = FrameBufferWindowWrapper.Instance.CurrentDisplayState;
		var physicalSize = displayState.PhysicalSize;
		var (degrees, transX, transY) = displayState.Orientation switch
		{
			DisplayOrientations.None => (0, 0d, 0d),
			DisplayOrientations.Landscape => (0, 0d, 0d),
			DisplayOrientations.Portrait => (90, physicalSize.Width, 0d),
			DisplayOrientations.LandscapeFlipped => (180, physicalSize.Width, physicalSize.Height),
			DisplayOrientations.PortraitFlipped => (-90, 0d, physicalSize.Height),
			_ => throw new ArgumentOutOfRangeException()
		};

		var rootTransform = BuildOrientationMatrix(degrees, transX, transY);
		Action<IDrawingSession>? overlay = (_cursorVisible ?? _receivedMouseEvent) ? DrawCursor : null;
		if (FrameBufferGpu.HasSurface)
		{
			// The GPU work does not draw: run it before the frame, which then needs no overlay (an overlay rules out a
			// partial repaint)
			FrameBufferGpu.RunPending();
		}
		else if (FrameBufferGpu.IsUsed)
		{
			// The surface comes from a frame's session: hand this one over
			var next = overlay;
			overlay = session =>
			{
				FrameBufferGpu.OnFrame(session);
				next?.Invoke(session);
			};
		}
		if (BusyIndicator is { IsShowing: true } busy)
		{
			var cursor = overlay;
			var windowSize = FrameBufferWindowWrapper.Instance.Bounds.Size;
			overlay = session =>
			{
				busy.Draw(session, windowSize);
				cursor?.Invoke(session);
			};
		}

		var context = (FrameBufferGraphicsContext)_swapChain!;
		// The target keeps what an overlay drew: the frame after the last overlay frame repaints whole as well, or the
		// overlay (busy indicator, cursor) stays behind wherever nothing else changes
		context.ComposesCursorOverlay = overlay is not null || _overlayInPresentedFrame;

		// Route the context's acquire to this renderer's orientation-aware target creation, reusing the current
		// target while the physical size is unchanged (portrait swaps width/height for the physical framebuffer).
		// Only the DRM renderer keeps the presented buffer on screen when nothing is flipped. The overlay has to land
		// on a fresh frame, and the first GPU work needs a frame to learn its surface.
		ct.SkipRepaintOfPresentedFrame = SkipsUnchangedFrames
			&& !(_cursorVisible ?? _receivedMouseEvent)
			&& BusyIndicator is not { IsShowing: true }
			&& !FrameBufferGpu.NeedsFrame;
		var acquired = false;
		context.SetAcquire((width, height) =>
		{
			acquired = true;
			if (displayState.IsPortrait)
			{
				(width, height) = (height, width);
			}
			return AcquireTarget(width, height);
		});

		ct.OnNativePlatformFrameRequested(context, rootTransform, overlay);
		if (acquired)
		{
			_overlayInPresentedFrame = overlay is not null;
		}
		// Nothing visible changed and the retained target still holds what is on screen: presenting it would only
		// spend a flip (a vblank) that the next real frame then waits for
		return acquired && !(SkipsUnchangedFrames && s_skipUnchanged && ct.LastPresentUnchanged);
	}

	// UNO_FRAMEBUFFER_FLIP_UNCHANGED=1 presents unchanged frames as well
	private static readonly bool s_skipUnchanged = Environment.GetEnvironmentVariable("UNO_FRAMEBUFFER_FLIP_UNCHANGED") != "1";

	/// <summary>The negotiated context this renderer drives.</summary>
	protected ISwapChain? SwapChain => _swapChain;

	/// <summary>The target for this frame (physical size); the current one while the size is unchanged.</summary>
	protected virtual IRenderTarget AcquireTarget(int width, int height)
		=> CurrentTarget is { } t && t.Width == width && t.Height == height ? t : CreateTarget(width, height);

	/// <summary>The renderer presents nothing when <see cref="Render"/> returns false (the screen keeps its buffer).</summary>
	protected virtual bool SkipsUnchangedFrames => false;

	private void DrawCursor(IDrawingSession session)
	{
		var p = FrameBufferPointerInputSource.Instance.MousePosition;
		var r = _cursorRadius;
		var rect = new Rect(p.X - r, p.Y - r, 2 * r, 2 * r);
		var radius = new Vector2(r, r);
		session.DrawRoundedRect(
			new RoundRectangle { Rect = rect, TopLeft = radius, TopRight = radius, BottomRight = radius, BottomLeft = radius },
			_cursorColor);
	}

	// Equivalent to a Skia canvas Translate(transX, transY) followed by RotateDegrees(degrees), packed into the
	// 2D-affine slots the neutral session's Concat(Matrix4x4) reads (M11/M12/M21/M22 = rotation, M41/M42 = translation).
	private static Matrix4x4 BuildOrientationMatrix(int degrees, double transX, double transY)
	{
		var m = Matrix3x2.CreateRotation((float)(degrees * Math.PI / 180.0)) * Matrix3x2.CreateTranslation((float)transX, (float)transY);
		return new Matrix4x4(
			m.M11, m.M12, 0, 0,
			m.M21, m.M22, 0, 0,
			/*  */ 0, /* */ 0, 1, 0,
			m.M31, m.M32, 0, 1);
	}

	public abstract void InvalidateRender();

	protected abstract IDisposable MakeCurrent();

	/// <summary>Creates the neutral render target the backend composes into for the given (physical) size.</summary>
	protected abstract IRenderTarget CreateTarget(int width, int height);

	public virtual void Dispose() { }
}
