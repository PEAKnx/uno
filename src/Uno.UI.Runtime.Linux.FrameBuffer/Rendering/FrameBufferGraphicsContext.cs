#nullable enable

using System;
using Uno.UI.Composition.Drawing;
using Uno.UI.Helpers;

namespace Uno.UI.Runtime;

/// <summary>
/// The Linux framebuffer host's neutral graphics context. The frame loop and present are owned by
/// <see cref="FrameBufferRenderer"/> (DRM page-flip / fbdev vsync), which wires <see cref="SetAcquire"/> with its
/// orientation-aware, size-cached target creation; <see cref="Present"/> is a no-op (the renderer flips/blits).
/// </summary>
internal sealed class FrameBufferGraphicsContext : ISwapChain, IGLDeviceContext
{
	private Func<int, int, IRenderTarget>? _acquire;

	public FrameBufferGraphicsContext(GraphicsContextKind kind) => Kind = kind;

	public GraphicsContextKind Kind { get; }

	// The software path composes into one persistent CPU buffer. The DRM/GLES path presents through 2-3 rotating GBM
	// buffers, where the acquired one still holds the content of a flip or two ago, so it composes into a retained
	// framebuffer that is copied into the GBM buffer at present (RetainedContents, set per frame by the renderer).
	// The mouse cursor is composed into the target too, so while it is drawn the frame has to be repainted whole,
	// otherwise every position it passed through stays behind.
	public bool PreservesContents => (Kind == GraphicsContextKind.Software || RetainedContents) && !ComposesCursorOverlay;

	/// <summary>Set by the GL renderer each frame: the acquired target still holds the previous frame.</summary>
	internal bool RetainedContents { get; set; }

	/// <summary>Set by <see cref="FrameBufferRenderer"/> each frame: whether it composes the cursor into the target.</summary>
	internal bool ComposesCursorOverlay { get; set; }

	// GL device face (used only when Kind == OpenGLES): supplies the GLES proc-address loader.
	public Func<string, nint> GetProcAddress => static name => EglHelper.EglGetProcAddress(name);

	internal void SetAcquire(Func<int, int, IRenderTarget> acquire) => _acquire = acquire;

	public IRenderTarget AcquireRenderTarget(int width, int height)
		=> (_acquire ?? throw new InvalidOperationException("FrameBufferRenderer has not wired target acquisition."))(width, height);

	public void Present() { }

	public void Dispose() { }
}
