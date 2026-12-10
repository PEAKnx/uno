using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Microsoft.UI.Xaml.Media;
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
	private readonly bool? _cursorVisible;
	private bool _receivedMouseEvent;

	public readonly record struct MouseIndicatorOptions(bool? ShowMouseCursor, float MouseCursorRadius, System.Drawing.Color MouseCursorColor);

	protected FrameBufferRenderer(IXamlRootHost host, MouseIndicatorOptions mouseIndicatorOptions)
	{
		_host = host;
		var c = mouseIndicatorOptions.MouseCursorColor;
		_overlay = new HostOverlay(mouseIndicatorOptions.MouseCursorRadius, Color.FromArgb(c.A, c.R, c.G, c.B));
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
	private readonly HostOverlay _overlay;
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
		if (FrameBufferGpu.HasSurface)
		{
			// The GPU work does not draw: run it before the frame
			FrameBufferGpu.RunPending();
		}
		// The surface comes from a frame's session and the target may change while this frame is acquired (which
		// resets it): hand every frame over so the surface is never left unset behind a frame
		var gpuHook = FrameBufferGpu.IsUsed;

		var overlay = _overlay.Update(
			(_cursorVisible ?? _receivedMouseEvent) ? FrameBufferPointerInputSource.Instance.MousePosition : null,
			BusyIndicator is { IsShowing: true } busy ? busy : null,
			FrameBufferWindowWrapper.Instance.Bounds.Size,
			gpuHook);

		var context = (FrameBufferGraphicsContext)_swapChain!;

		// Route the context's acquire to this renderer's orientation-aware target creation, reusing the current
		// target while the physical size is unchanged (portrait swaps width/height for the physical framebuffer).
		// Only the DRM renderer keeps the presented buffer on screen when nothing is flipped. The first GPU work
		// needs a frame to learn its surface.
		ct.SkipRepaintOfPresentedFrame = SkipsUnchangedFrames && !FrameBufferGpu.NeedsFrame;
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
		// Nothing visible changed and the retained target still holds what is on screen: presenting it would only
		// spend a flip (a vblank) that the next real frame then waits for
		return acquired && !(SkipsUnchangedFrames && ct.LastPresentUnchanged);
	}

	/// <summary>The negotiated context this renderer drives.</summary>
	protected ISwapChain? SwapChain => _swapChain;

	/// <summary>The target for this frame (physical size); the current one while the size is unchanged.</summary>
	protected virtual IRenderTarget AcquireTarget(int width, int height)
		=> CurrentTarget is { } t && t.Width == width && t.Height == height ? t : CreateTarget(width, height);

	/// <summary>The renderer presents nothing when <see cref="Render"/> returns false (the screen keeps its buffer).</summary>
	protected virtual bool SkipsUnchangedFrames => false;

	/// <summary>Cursor, busy indicator and GPU hook of the frame, as one host overlay; render thread only.</summary>
	private sealed class HostOverlay(float cursorRadius, Color cursorColor) : IHostOverlay
	{
		// Antialiasing margin around the cursor circle
		private const float CursorMargin = 1;

		private readonly List<Rect> _bounds = new();
		private long _version;
		private Point? _cursor;
		private DRMBusyIndicator? _busy;
		private Size _windowSize;
		private bool _gpuHook;

		public IReadOnlyList<Rect> Bounds => _bounds;

		public long Version => _version;

		/// <summary>Null when there is nothing to draw.</summary>
		public IHostOverlay? Update(Point? cursor, DRMBusyIndicator? busy, Size windowSize, bool gpuHook)
		{
			_cursor = cursor;
			_busy = busy;
			_windowSize = windowSize;
			_gpuHook = gpuHook;

			var bounds = new List<Rect>(2);
			if (cursor is { } p)
			{
				var half = cursorRadius + CursorMargin;
				bounds.Add(new Rect(p.X - half, p.Y - half, 2 * half, 2 * half));
			}
			if (busy is not null)
			{
				bounds.Add(DRMBusyIndicator.GetBounds(windowSize));
			}

			// The spinner moves on every frame, the other parts only with their bounds
			if (busy is not null || !bounds.SequenceEqual(_bounds))
			{
				_version++;
			}
			_bounds.Clear();
			_bounds.AddRange(bounds);

			return cursor is null && busy is null && !gpuHook ? null : this;
		}

		public void Draw(IDrawingSession session)
		{
			if (_gpuHook)
			{
				FrameBufferGpu.OnFrame(session);
			}
			_busy?.Draw(session, _windowSize);
			if (_cursor is { } p)
			{
				var rect = new Rect(p.X - cursorRadius, p.Y - cursorRadius, 2 * cursorRadius, 2 * cursorRadius);
				var radius = new Vector2(cursorRadius, cursorRadius);
				session.DrawRoundedRect(
					new RoundRectangle { Rect = rect, TopLeft = radius, TopRight = radius, BottomRight = radius, BottomLeft = radius },
					cursorColor);
			}
		}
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
