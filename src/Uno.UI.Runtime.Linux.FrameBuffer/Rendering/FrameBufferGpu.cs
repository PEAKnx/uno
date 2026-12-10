// Added by PEAKnx GmbH (2026), see https://github.com/PEAKnx/uno/commits/pnx/7.0.65
#nullable enable
using System;
using System.Collections.Concurrent;
using Uno.Foundation.Logging;
using Uno.UI.Composition.Drawing;

namespace Uno.UI.Runtime;

/// <summary>
/// GPU interop for apps on the DRM (OpenGL ES) renderer: work on the render thread with the GL context current, e.g.
/// importing hardware decoded video frames (DMA-BUF) as textures without copying them.
/// </summary>
public static class FrameBufferGpu
{
	private static readonly ConcurrentQueue<Action<object>> s_pending = new();
	private static DRMRenderer? s_renderer;
	// Native surface of the last presented frame (render thread); the backend keeps it until the size changes
	private static volatile object? s_surface;
	private static volatile bool s_used;

	/// <summary>True while the DRM renderer renders (false with the software renderer).</summary>
	public static bool IsAvailable => s_renderer is not null;

	/// <summary>
	/// Runs <paramref name="action"/> on the render thread with the GL context current, without presenting a frame (the
	/// first call waits for the next frame). Its argument is the native surface of the frame's drawing session (the
	/// <c>SKCanvas</c> with the Skia backend, whose <c>Context</c> is the GRContext). Raw GL calls in the action must
	/// reset the backend's cached GL state (<c>GRContext.ResetContext</c>). Any thread. False if there is no GPU renderer.
	/// </summary>
	public static bool TryInvoke(Action<object> action)
	{
		var renderer = s_renderer;
		if (renderer is null)
		{
			return false;
		}
		s_used = true;
		s_pending.Enqueue(action);
		if (s_surface is null)
		{
			renderer.InvalidateRender();
		}
		else
		{
			renderer.RequestGpuWork();
		}
		return true;
	}

	/// <summary>The surface is known: work runs without a frame.</summary>
	internal static bool HasSurface => s_surface is not null;

	/// <summary>Render thread: the target changed, so the next frame provides the surface again.</summary>
	internal static void ResetSurface() => s_surface = null;

	/// <summary>Work is waiting for the first frame, which provides the surface.</summary>
	internal static bool NeedsFrame => s_surface is null && !s_pending.IsEmpty;

	/// <summary>True once an app used the interop: the renderer then hands each frame's session to <see cref="OnFrame"/>.</summary>
	internal static bool IsUsed => s_used;

	internal static void Attach(DRMRenderer renderer) => s_renderer = renderer;

	internal static void Detach(DRMRenderer renderer)
	{
		if (ReferenceEquals(s_renderer, renderer))
		{
			s_renderer = null;
			s_surface = null;
		}
	}

	/// <summary>Render thread, host overlay of each presented frame: keeps the surface and runs pending work.</summary>
	internal static void OnFrame(IDrawingSession session)
	{
		var surface = session.NativeSurface;
		s_surface = surface;
		if (surface is null && !s_pending.IsEmpty)
		{
			// A frame's session without a native surface: the actions can never run
			while (s_pending.TryDequeue(out _))
			{
			}
			typeof(FrameBufferGpu).LogWarn()?.Warn("The drawing backend exposes no native surface; GPU actions dropped.");
			return;
		}
		RunPending();
	}

	/// <summary>Render thread or page-flip thread, GL context current.</summary>
	internal static void RunPending()
	{
		if (s_pending.IsEmpty)
		{
			return;
		}
		if (s_surface is not { } surface)
		{
			// The target changed and the next frame provides the surface: keep the actions (a dropped one could be
			// a web view frame that is never completed) and ask for that frame
			s_renderer?.InvalidateRender();
			return;
		}
		while (s_pending.TryDequeue(out var action))
		{
			try
			{
				action(surface);
			}
			catch (Exception e)
			{
				typeof(FrameBufferGpu).LogError()?.Error("A render thread action failed.", e);
			}
		}
	}
}
