using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using Windows.Foundation;
using Uno.UI.Composition.Drawing;
using Uno.UI.Runtime.Native;
using Uno.Foundation.Logging;
using System.Text.RegularExpressions;
using System.Threading;
using Windows.Graphics.Display;
using Windows.Graphics.Interop.Direct2D;
using Microsoft.UI.Xaml.Media;
using Uno.Disposables;
using Uno.UI.Helpers;
using Uno.UI.Dispatching;
using Uno.UI.Hosting;
using Uno.UI.Runtime.Linux.FrameBuffer.UI;
using System.Runtime.CompilerServices;

namespace Uno.UI.Runtime
{
	internal partial class DRMRenderer : FrameBufferRenderer
	{
		private const uint DefaultFramebuffer = 0;

		private readonly IntPtr _eglDisplay;
		private readonly IntPtr _glContext;
		private readonly IntPtr _eglSurface;
		private readonly int _samples;
		private readonly int _stencil;
		private readonly GraphicsColorFormat _colorFormat;

		private DRMGLRenderTarget? _target;
		// Composes every frame into a retained framebuffer that is copied into the GBM buffer at present, so the
		// previous frame survives and the compositor may repaint only the damaged regions (partial repaint).
		// UNO_FRAMEBUFFER_RETAINED=0 composes straight into the GBM buffer and repaints every frame whole.
		private readonly GLRetainedFramebuffer? _retained =
			Environment.GetEnvironmentVariable("UNO_FRAMEBUFFER_RETAINED") == "0" ? null : new(EglHelper.EglGetProcAddress);
		private GlDisableDel? _glDisable;
		private delegate void GlDisableDel(uint capability);
		private const uint GL_SCISSOR_TEST = 0x0C11;
		private readonly IntPtr _gbmTargetSurface;
		private readonly int _card;
		// Render node mode (UNO_FRAMEBUFFER_RENDER_NODE): GBM/EGL render on this GPU render node and the display card
		// (_card) imports the buffers for scanout, for SoCs whose display controller has no GPU (Raspberry Pi 5/CM5:
		// V3D renderD128, DSI/HDMI on another card). -1: the display card renders as well.
		private readonly int _renderFd = -1;
		// GEM handles imported into the display card, by framebuffer id
		private readonly System.Collections.Concurrent.ConcurrentDictionary<uint, uint> _importedHandles = new();
		private IntPtr _currentBo;
		// Page-flip thread: the buffer of the flip in flight, and one drawn ahead waiting for it to land
		private IntPtr _flipBo;
		private IntPtr _queuedBo;
		private readonly uint _crtc;
		private readonly uint _encoder;
		// One word, so a request made while a flip is in flight can never slip between the flip handler's
		// "nothing pending" check and its return to idle. Only the page-flip thread draws: a request either wakes it
		// (FlipRequested) or leaves a frame for the flip in flight to draw when it completes (FlipInFlightWithPending).
		private const int FlipIdle = 0;
		private const int FlipInFlight = 1;
		private const int FlipInFlightWithPending = 2;
		private const int FlipRequested = 3;
		private const int EINTR = 4;
		private const short POLLIN = 1;
		private int _flipState;
		private readonly int _wakeFd;
		private readonly GCHandle _selfHandle;

		private LibDrm.drmModeCrtc _savedCrtc;
		private uint _savedConnectorId;
		private volatile bool _disposed;
		private bool _crtcRestored;
		// Display power (DPMS) through DRMDisplayPower: no frames are drawn while off, one is drawn on wake
		private readonly object _dpmsLock = new();
		private uint _connectorId;
		private uint _dpmsPropertyId;
		private volatile bool _displayOff;
		// FrameBufferGpu work waiting for the page-flip thread (no frame needed)
		private int _gpuWorkRequested;

		public readonly record struct DRMInitOptions(string? CardPath, FramebufferHostBuilder.DRMConnectorChooserDelegate? DRMConnectorChooser, FramebufferHostBuilder.DRMFourCCColorFormat GBMSurfaceColorFormat);

		public unsafe DRMRenderer(IXamlRootHost host, DRMInitOptions drmInitOptions, MouseIndicatorOptions mouseIndicatorOptions) : base(host, mouseIndicatorOptions)
		{
			_selfHandle = GCHandle.Alloc(this);

			if (drmInitOptions.CardPath is not null)
			{
				_card = Libc.open(drmInitOptions.CardPath, Libc.O_RDWR, 0);
				if (_card == -1)
				{
					var errno = Marshal.GetLastWin32Error();
					var errnoStringPtr = Libc.strerror(errno);
					var errorString = Marshal.PtrToStringAnsi(errnoStringPtr);
					throw new InvalidOperationException($"Couldn't open {drmInitOptions.CardPath} ({errno}): {errorString}");
				}
				else
				{
					this.LogInfo()?.Info($"Found DRM device {drmInitOptions.CardPath}");
				}
			}
			else
			{
				var files = Directory.GetFiles("/dev/dri/");

				foreach (var file in files)
				{
					if (DRMCardPathRegex().Match(file).Success)
					{
						_card = Libc.open(file, Libc.O_RDWR, 0);
						if (_card == -1)
						{
							var errno = Marshal.GetLastWin32Error();
							var errnoStringPtr = Libc.strerror(errno);
							var errorString = Marshal.PtrToStringAnsi(errnoStringPtr);
							this.LogDebug()?.LogDebug($"Couldn't open {file} ({errno}): {errorString}");
						}
						else
						{
							this.LogInfo()?.Info($"Found DRM device {file}");
							break;
						}
					}
				}
				if (_card == -1)
				{
					throw new FileNotFoundException("Couldn't open any DRM card matching /dev/dri/card[0-9]+");
				}
			}

			var resources = new DrmResources(_card);
			this.LogDebug()?.Debug($"DRM resources dump:\n{resources.Dump()}");

			if (resources.Connectors.Count == 0)
			{
				throw new Exception("No DRM connectors found");
			}

			var connectors =
				resources.Connectors
				.Where(c => c is { Connection: DrmModeConnection.DRM_MODE_CONNECTED, Modes.Count: > 0 })
				.ToList();
			DrmConnector? connector = default;
			if (drmInitOptions.DRMConnectorChooser is { } chooser)
			{
				var connectorsForChooser =
					connectors
						.Select(c => new FramebufferHostBuilder.DRMConnector((uint)c.ConnectorType, c.ConnectorTypeId, c.Id, c.Name))
						.ToList();
				if (chooser(connectorsForChooser) is var chosenConnectorIndex && connectorsForChooser.Count > chosenConnectorIndex && chosenConnectorIndex >= 0)
				{
					connector = connectors[chosenConnectorIndex];
				}
				else
				{
					throw new InvalidOperationException($"The connector chosen with {nameof(FramebufferHostBuilder.DRMConnectorChooser)} does not have a usable CRTC+encoder combination");
				}
			}
			else
			{
				// We use the first connector that has a usable encoder+crtc combination
				foreach (var connectorCandidate in connectors)
				{
					var encoderIds = resources.Encoders.Keys.AsEnumerable();
					if (resources.Encoders.ContainsKey(connectorCandidate.EncoderId))
					{
						// if connector is already modeset to use a specific encoder, then let's try reusing it first
						encoderIds = encoderIds.Prepend(connectorCandidate.EncoderId);
					}
					foreach (var encoderId in encoderIds)
					{
						var encoder = resources.Encoders[encoderId];
						if (encoder.PossibleCrtcs.Any(crtc => crtc.crtc_id == encoder.Encoder.crtc_id))
						{
							connector = connectorCandidate;
							_encoder = encoderId;
							_crtc = encoder.Encoder.crtc_id;
							break;
						}
						else if (encoder.PossibleCrtcs.Count > 0)
						{
							connector = connectorCandidate;
							_encoder = encoderId;
							// possible crtcs are ordered from best to worst
							_crtc = encoder.PossibleCrtcs.First().crtc_id;
							break;
						}
					}
				}

				if (connector is null)
				{
					throw new InvalidOperationException("Cannot find any connectors with a usable CRTC+encoder combination");
				}
			}

			Debug.Assert(connector is not null && resources.Encoders[_encoder].PossibleCrtcs.Any(crtc => _crtc == crtc.crtc_id));

			var modeInfo = connector.Modes.FirstOrDefault(m => m.IsPreferred, connector.Modes[0]);

			var renderNode = Environment.GetEnvironmentVariable("UNO_FRAMEBUFFER_RENDER_NODE");
			if (!string.IsNullOrEmpty(renderNode))
			{
				_renderFd = Libc.open(renderNode, Libc.O_RDWR, 0);
				if (_renderFd == -1)
				{
					throw new InvalidOperationException($"Couldn't open the render node {renderNode} ({Marshal.GetLastWin32Error()})");
				}
				this.LogInfo()?.Info($"Rendering on {renderNode}, scanout on the display card");
			}
			var device = LibDrm.gbm_create_device(_renderFd != -1 ? _renderFd : _card);
			if (device == IntPtr.Zero)
			{
				throw new InvalidOperationException($"{nameof(LibDrm.gbm_create_device)} failed");
			}
			_gbmTargetSurface = LibDrm.gbm_surface_create(device, modeInfo.Resolution.Width, modeInfo.Resolution.Height, drmInitOptions.GBMSurfaceColorFormat.ToInt(), _renderFd != -1
				// Not allocated for scanout: the display card imports the buffer, which must be linear for it
				? LibDrm.GbmBoFlags.GBM_BO_USE_RENDERING | LibDrm.GbmBoFlags.GBM_BO_USE_LINEAR
				: LibDrm.GbmBoFlags.GBM_BO_USE_SCANOUT | LibDrm.GbmBoFlags.GBM_BO_USE_RENDERING);
			_colorFormat = ToColorFormat(drmInitOptions.GBMSurfaceColorFormat);
			if (_gbmTargetSurface == IntPtr.Zero)
			{
				throw new InvalidOperationException($"{nameof(LibDrm.gbm_surface_create)} failed");
			}

			try
			{
				_eglDisplay = EglHelper.EglGetPlatformDisplay(/* EGL_PLATFORM_GBM_KHR */ 0x31D7, device, null);
				if (_eglDisplay == IntPtr.Zero)
				{
					throw new InvalidOperationException($"{nameof(EglHelper.EglGetPlatformDisplay)} failed : {Enum.GetName(EglHelper.EglGetError())}");
				}
			}
			catch (Exception e)
			{
				this.LogDebug()?.Debug(e.Message);
				_eglDisplay = EglHelper.EglGetPlatformDisplayEXT(/* EGL_PLATFORM_GBM_KHR */ 0x31D7, device, null);
				if (_eglDisplay == IntPtr.Zero)
				{
					throw new InvalidOperationException($"{nameof(EglHelper.EglGetPlatformDisplayEXT)} failed : {Enum.GetName(EglHelper.EglGetError())}");
				}
			}

			(_eglSurface, _glContext, var major, var minor, _samples, _stencil)
				= EglHelper.InitializeGles2Context(_eglDisplay, _gbmTargetSurface);
			if (this.Log().IsEnabled(LogLevel.Information))
			{
				this.Log().Info($"Found EGL version {major}.{minor}.");
			}

			using var _ = MakeCurrent();

			this.Log().Info($"Using {EglHelper.GetGlVersionString()} for rendering.");

			if (!EglHelper.EglSwapBuffers(_eglDisplay, _eglSurface))
			{
				if (this.Log().IsEnabled(LogLevel.Error))
				{
					this.Log().Error($"{nameof(EglHelper.EglSwapBuffers)} failed during Renderer init: {Enum.GetName(EglHelper.EglGetError())}");
				}
			}

			var bo = LibDrm.gbm_surface_lock_front_buffer(_gbmTargetSurface);
			if (bo == IntPtr.Zero)
			{
				throw new InvalidOperationException($"{nameof(LibDrm.gbm_surface_lock_front_buffer)} failed during DRM CRTC setup.");
			}
			var fbId = CreateFbForBo(bo);
			var connectorId = connector.Id;
			var mode = modeInfo.Mode;

			// Save the current CRTC state so we can restore it on exit, which allows
			// the kernel fbcon to reattach and the CLI prompt to reappear.
			var savedCrtc = LibDrm.drmModeGetCrtc(_card, _crtc);
			if (savedCrtc != null)
			{
				_savedCrtc = *savedCrtc;
				_savedConnectorId = connectorId;
				LibDrm.drmModeFreeCrtc(savedCrtc);
			}

			var res = LibDrm.drmModeSetCrtc(_card, _crtc, fbId, 0, 0, &connectorId, 1, &mode);
			if (res != 0)
			{
				throw new InvalidOperationException($"{nameof(LibDrm.drmModeSetCrtc)} failed with error code {res}");
			}

			_currentBo = bo;
			_connectorId = connectorId;
			_dpmsPropertyId = FindConnectorProperty(connectorId, "DPMS");
			DRMDisplayPower.Renderer = this;
			FrameBufferGpu.Attach(this);
			// No frame before the first window: rendering needs its CompositionTarget
			BusyIndicator = DRMBusyIndicator.TryStart(
				() => { if (_host.RootElement?.Visual.CompositionTarget is not null) { InvalidateRender(); } },
				() => !_displayOff && !_disposed);

			FrameBufferWindowWrapper.Instance.SetSize(new Size(modeInfo.Resolution.Width, modeInfo.Resolution.Height));

			_wakeFd = Libc.eventfd(0, Libc.EFD_CLOEXEC);
			if (_wakeFd == -1)
			{
				throw new InvalidOperationException($"{nameof(Libc.eventfd)} failed ({Marshal.GetLastWin32Error()})");
			}

			new Thread(PageFlipLoop) { IsBackground = true, Name = "DRM pageflip loop" }.Start();
		}

		private unsafe int CalculateRefreshRate(LibDrm.drmModeModeInfo* mode)
		{
			var res = (int)(mode->clock * 1000000L / mode->htotal + mode->vtotal / 2) / mode->vtotal;

			if ((mode->flags & /* DRM_MODE_FLAG_INTERLACE */ (1 << 4)) != 0)
			{
				res *= 2;
			}

			if ((mode->flags & /* DRM_MODE_FLAG_DBLSCAN */ (1 << 5)) != 0)
			{
				res /= 2;
			}

			if (mode->vscan > 1)
			{
				res /= mode->vscan;
			}

			return res / 1000;
		}

		public override void InvalidateRender()
		{
			if (_disposed)
			{
				return;
			}

			while (true)
			{
				switch (Volatile.Read(ref _flipState))
				{
					case FlipIdle:
						if (Interlocked.CompareExchange(ref _flipState, FlipRequested, FlipIdle) == FlipIdle)
						{
							WakePageFlipThread();
							return;
						}
						break;
					case FlipInFlight:
						// Only one flip can be queued; the flip handler draws and flips the newest content once it lands.
						if (Interlocked.CompareExchange(ref _flipState, FlipInFlightWithPending, FlipInFlight) == FlipInFlight)
						{
							if (s_pipelined)
							{
								WakePageFlipThread();
							}
							return;
						}
						break;
					default:
						return;
				}
			}
		}

		private unsafe void WakePageFlipThread()
		{
			ulong one = 1;
			Libc.write(_wakeFd, &one, 8);
		}

		// Draws the current content, then flips to it. Drawing ahead of the request instead (in the flip handler)
		// presents a buffer drawn before the content it is answering existed, which leaves the screen a frame behind.
		private unsafe void DrawAndFlip()
		{
			while (!Render())
			{
				// Nothing new: the presented frame stays on screen and no flip is in flight any more. A request made
				// meanwhile (typically the UI thread's, after recording the new content) is drawn right away.
				if (Interlocked.CompareExchange(ref _flipState, FlipIdle, FlipInFlight) == FlipInFlight)
				{
					return;
				}
				if (Interlocked.CompareExchange(ref _flipState, FlipInFlight, FlipInFlightWithPending) != FlipInFlightWithPending)
				{
					return;
				}
			}

			using (MakeCurrent())
			{
				if (_target?.FramebufferId is { } id && id != DefaultFramebuffer)
				{
					// The blit is clipped by the scissor test, which the backend leaves enabled around the damage it
					// last painted
					_glDisable?.Invoke(GL_SCISSOR_TEST);
					_retained!.BlitToDefault();
				}
				SwapBuffers();
			}
			Flip(LockFrontBuffer());
			TryDrawAhead();
		}

		private void SwapBuffers()
		{
			if (!EglHelper.EglSwapBuffers(_eglDisplay, _eglSurface) && this.Log().IsEnabled(LogLevel.Error))
			{
				this.Log().Error($"{nameof(EglHelper.EglSwapBuffers)} failed.");
			}
		}

		private IntPtr LockFrontBuffer()
		{
			var bo = LibDrm.gbm_surface_lock_front_buffer(_gbmTargetSurface);
			if (bo == IntPtr.Zero)
			{
				throw new InvalidOperationException($"{nameof(LibDrm.gbm_surface_lock_front_buffer)} failed");
			}
			return bo;
		}

		// The buffer on screen is released once the flip away from it landed (OnPageFlipCore): a buffer drawn ahead
		// must not reuse it while it is still scanned out.
		private unsafe void Flip(IntPtr bo)
		{
			var fb = CreateFbForBo(bo);
			var res = LibDrm.drmModePageFlip(_card, _crtc, fb, LibDrm.DrmModePageFlip.Event, (void*)GCHandle.ToIntPtr(_selfHandle));
			if (res != 0)
			{
				LibDrm.gbm_surface_release_buffer(_gbmTargetSurface, bo);
				throw new InvalidOperationException($"{nameof(LibDrm.drmModePageFlip)} failed ({res})");
			}
			_flipBo = bo;
		}

		// Pipelined flips: a request made while a flip is in flight is drawn right away into a free buffer, which the
		// flip handler submits as soon as the flip in flight lands. Otherwise drawing only starts after the flip
		// landed, and a frame whose GPU work misses that vblank takes two (x64 ControlMicro: ~20 instead of ~30 FPS).
		// Page-flip thread only. UNO_FRAMEBUFFER_PIPELINED_FLIPS=0 turns it off.
		private static readonly bool s_pipelined = Environment.GetEnvironmentVariable("UNO_FRAMEBUFFER_PIPELINED_FLIPS") != "0";

		private void TryDrawAhead()
		{
			if (!s_pipelined || _disposed || _displayOff || _queuedBo != IntPtr.Zero || _flipBo == IntPtr.Zero
				|| Volatile.Read(ref _flipState) != FlipInFlightWithPending
				|| LibDrm.gbm_surface_has_free_buffers(_gbmTargetSurface) == 0
				|| Interlocked.CompareExchange(ref _flipState, FlipInFlight, FlipInFlightWithPending) != FlipInFlightWithPending)
			{
				return;
			}

			try
			{
				if (!Render())
				{
					// Nothing new; the flip in flight goes idle when it lands unless a request comes in meanwhile
					return;
				}
				using (MakeCurrent())
				{
					if (_target?.FramebufferId is { } id && id != DefaultFramebuffer)
					{
						_glDisable?.Invoke(GL_SCISSOR_TEST);
						_retained!.BlitToDefault();
					}
					SwapBuffers();
				}
				_queuedBo = LockFrontBuffer();
			}
			catch (Exception e)
			{
				this.LogError()?.Error($"Drawing ahead of the DRM flip failed: {e}");
				// The flip handler draws the request once the flip in flight lands
				Interlocked.CompareExchange(ref _flipState, FlipInFlightWithPending, FlipInFlight);
			}
		}

		protected override IDisposable MakeCurrent()
		{
			var glContext = EglHelper.EglGetCurrentContext();
			var readSurface = EglHelper.EglGetCurrentSurface(EglHelper.EGL_READ);
			var drawSurface = EglHelper.EglGetCurrentSurface(EglHelper.EGL_DRAW);
			if (!EglHelper.EglMakeCurrent(_eglDisplay, _eglSurface, _eglSurface, _glContext))
			{
				if (this.Log().IsEnabled(LogLevel.Error))
				{
					this.Log().Error($"{nameof(EglHelper.EglMakeCurrent)} failed.");
				}
			}
			return Disposable.Create(() =>
			{
				if (!EglHelper.EglMakeCurrent(_eglDisplay, drawSurface, readSurface, glContext))
				{
					if (this.Log().IsEnabled(LogLevel.Error))
					{
						this.Log().Error($"{nameof(EglHelper.EglMakeCurrent)} failed.");
					}
				}
			});
		}

		private unsafe void PageFlipLoop()
		{
			var ctx = new LibDrm.DrmEventContext
			{
				version = 4,
				page_flip_handler2 = &OnPageFlip
			};
			var fds = stackalloc pollfd[2];
			while (!_disposed)
			{
				fds[0] = new pollfd { events = POLLIN, fd = _card };
				fds[1] = new pollfd { events = POLLIN, fd = _wakeFd };
				var res = Libc.poll(fds, new IntPtr(2), -1);
				if (res < 0)
				{
					var errno = Marshal.GetLastWin32Error();
					if (errno == EINTR)
					{
						// poll(2) is never restarted after a signal handler, whatever SA_RESTART says.
						continue;
					}

					var errnoStringPtr = Libc.strerror(errno);
					var errorString = Marshal.PtrToStringAnsi(errnoStringPtr);
					throw new InvalidOperationException($"{nameof(Libc.poll)} failed ({errno}) : {errorString}");
				}

				// Flip completions first: a request can only have woken this thread from idle, after the last one landed.
				if ((fds[0].revents & POLLIN) != 0)
				{
					res = LibDrm.drmHandleEvent(_card, &ctx);
					if (res != 0)
					{
						throw new InvalidOperationException($"{nameof(LibDrm.drmHandleEvent)} failed ({res})");
					}
				}

				if ((fds[1].revents & POLLIN) != 0)
				{
					ulong count;
					Libc.read(_wakeFd, &count, 8);
					if (Interlocked.Exchange(ref _gpuWorkRequested, 0) != 0)
					{
						RunGpuWork();
					}
					OnRequested();
					TryDrawAhead();
				}
			}
		}

		[UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
		private static unsafe void OnPageFlip(int fd, uint sequence, uint tv_sec, uint tv_usec, uint crtd_id, void* user_data)
		{
			var handle = GCHandle.FromIntPtr((IntPtr)user_data);
			var @this = (DRMRenderer)handle.Target!;
			if (@this._disposed)
			{
				return;
			}
			@this.OnPageFlipCore();
		}

		// Nothing may throw out of OnPageFlip: it is called from libdrm's frame, where a managed exception terminates
		// the process, and a flip gate left closed stalls the loop for good.
		private void OnPageFlipCore()
		{
			try
			{
				if (_flipBo != IntPtr.Zero)
				{
					LibDrm.gbm_surface_release_buffer(_gbmTargetSurface, _currentBo);
					_currentBo = _flipBo;
					_flipBo = IntPtr.Zero;
				}
				if (_queuedBo != IntPtr.Zero)
				{
					// Still in flight; requests made meanwhile stay pending. Also while the display goes off: DPMS is set
					// only after the last flip landed (SetDisplayOn).
					var queued = _queuedBo;
					_queuedBo = IntPtr.Zero;
					Flip(queued);
					TryDrawAhead();
					return;
				}

				// Only a CAS may return the gate to idle: a request can turn InFlight into InFlightWithPending at any
				// point, and an unconditional write would discard it with nothing left to ask again.
				while (true)
				{
					switch (Volatile.Read(ref _flipState))
					{
						case FlipInFlight:
							if (Interlocked.CompareExchange(ref _flipState, FlipIdle, FlipInFlight) == FlipInFlight)
							{
								return;
							}
							break;
						case FlipInFlightWithPending:
							if (_displayOff)
							{
								// Drawn on wake (SetDisplayOn)
								if (Interlocked.CompareExchange(ref _flipState, FlipIdle, FlipInFlightWithPending) == FlipInFlightWithPending)
								{
									return;
								}
								break;
							}
							if (Interlocked.CompareExchange(ref _flipState, FlipInFlight, FlipInFlightWithPending) == FlipInFlightWithPending)
							{
								DrawAndFlip();
								return;
							}
							break;
						default:
							throw new InvalidOperationException("A page flip completed while no flip was in flight.");
					}
				}
			}
			catch (Exception e)
			{
				this.LogError()?.Error($"The DRM page-flip handler failed: {e}");
				ResetFlipStateAfterFailure();
			}
		}

		// Starts a frame for a request made while idle. A failed CAS means the request was already served.
		private void OnRequested()
		{
			if (_disposed)
			{
				return;
			}
			if (_displayOff)
			{
				// Drawn on wake (SetDisplayOn)
				Interlocked.CompareExchange(ref _flipState, FlipIdle, FlipRequested);
				return;
			}
			if (Interlocked.CompareExchange(ref _flipState, FlipInFlight, FlipRequested) != FlipRequested)
			{
				return;
			}

			try
			{
				DrawAndFlip();
			}
			catch (Exception e)
			{
				this.LogError()?.Error($"The DRM frame failed: {e}");
				ResetFlipStateAfterFailure();
			}
		}

		// A request that arrived while the failed frame was in progress is still owed a frame. It is posted rather than
		// served inline, so a persistent failure (lost DRM master) retries at the dispatcher's pace instead of spinning.
		private void ResetFlipStateAfterFailure()
		{
			if (Interlocked.Exchange(ref _flipState, FlipIdle) == FlipInFlightWithPending)
			{
				NativeDispatcher.Main.Enqueue(InvalidateRender, NativeDispatcherPriority.Normal);
			}
		}

		/// <summary>Any thread: runs pending <see cref="FrameBufferGpu"/> work on the page-flip thread without a frame.</summary>
		internal void RequestGpuWork()
		{
			if (!_disposed && Interlocked.Exchange(ref _gpuWorkRequested, 1) == 0)
			{
				WakePageFlipThread();
			}
		}

		private void RunGpuWork()
		{
			try
			{
				using (MakeCurrent())
				{
					FrameBufferGpu.RunPending();
				}
			}
			catch (Exception e)
			{
				this.LogError()?.Error($"GPU work on the page-flip thread failed: {e}");
			}
		}

		/// <summary>Switches the display off (DPMS) or on; drawing pauses while off, the current content is drawn on wake.</summary>
		internal bool SetDisplayOn(bool on)
		{
			lock (_dpmsLock)
			{
				if (_disposed || _dpmsPropertyId == 0)
				{
					this.LogError()?.Error($"Display power not available (disposed: {_disposed}, DPMS property: {_dpmsPropertyId}).");
					return false;
				}

				if (!on)
				{
					_displayOff = true;
					// A page flip on an inactive CRTC fails; let the one in flight land first
					var wait = Stopwatch.StartNew();
					while (Volatile.Read(ref _flipState) is FlipInFlight or FlipInFlightWithPending && wait.ElapsedMilliseconds < 1000)
					{
						Thread.Sleep(2);
					}
				}

				var res = DRMDisplayPowerNative.drmModeConnectorSetProperty(_card, _connectorId, _dpmsPropertyId, on ? DRMDisplayPowerNative.DpmsOn : DRMDisplayPowerNative.DpmsOff);
				if (res != 0)
				{
					this.LogError()?.Error($"Setting DPMS {(on ? "on" : "off")} failed ({res}).");
				}
				else
				{
					this.LogInfo()?.Info($"Display switched {(on ? "on" : "off")}.");
				}

				if (on || res != 0)
				{
					_displayOff = false;
					// Frames skipped while off are not on screen
					InvalidateRender();
				}
				return res == 0;
			}
		}

		private unsafe uint FindConnectorProperty(uint connectorId, string name)
		{
			var connector = LibDrm.drmModeGetConnectorCurrent(_card, connectorId);
			if (connector == null)
			{
				return 0;
			}
			try
			{
				for (var i = 0; i < connector->count_props; i++)
				{
					if (DRMDisplayPowerNative.GetPropertyName(_card, connector->props[i]) == name)
					{
						return connector->props[i];
					}
				}
				return 0;
			}
			finally
			{
				LibDrm.drmModeFreeConnector(connector);
			}
		}

		protected override IRenderTarget? CurrentTarget => _target;

		// A page flip keeps the presented buffer on screen: a request without new content needs no repaint
		protected override bool SkipsUnchangedFrames => true;

		// The EGL window surface's default framebuffer (FBO 0) is the compose target; the Skia backend builds and
		// owns the GRContext-GLES over it via the neutral IGLRenderTarget seam.
		protected override IRenderTarget CreateTarget(int width, int height)
			=> _target = new DRMGLRenderTarget(width, height, _samples, _stencil, _colorFormat, DefaultFramebuffer);

		// A frame repainting at least this share of the screen is drawn straight into the GBM buffer: the copy out of
		// the retained framebuffer costs more than the partial repaint saves (CM5 scrolling: ~48 instead of ~58 FPS).
		// The retained framebuffer then misses that frame and the next frame drawn into it repaints whole.
		// UNO_FRAMEBUFFER_DIRECT_DAMAGE=<0..1>, 1 or more never draws direct.
		private static readonly double s_directDamage =
			double.TryParse(Environment.GetEnvironmentVariable("UNO_FRAMEBUFFER_DIRECT_DAMAGE"), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var d) ? d : 0.5;
		private bool _retainedStale;
		private DRMGLRenderTarget? _otherTarget;

		// Render thread, context current
		protected override IRenderTarget AcquireTarget(int width, int height)
		{
			var context = (FrameBufferGraphicsContext)SwapChain!;
			var coverage = _host.RootElement?.Visual.CompositionTarget is CompositionTarget ct ? ct.PendingDamageCoverage : 1;
			var direct = _retained is not null && coverage > 0 && coverage >= s_directDamage;
			var preserved = false;
			var retained = !direct && _retained is not null && _retained.TryResize(width, height, out preserved);
			context.RetainedContents = retained && preserved && !_retainedStale;
			if (retained)
			{
				_retainedStale = false;
			}
			else if (direct)
			{
				_retainedStale = true;
			}
			var id = retained ? _retained!.FramebufferId : DefaultFramebuffer;
			if (_target is { } t && t.Width == width && t.Height == height && t.FramebufferId == id)
			{
				return t;
			}
			if (_otherTarget is { } o && o.Width == width && o.Height == height && o.FramebufferId == id)
			{
				(_otherTarget, _target) = (_target, o);
				FrameBufferGpu.ResetSurface();
				return o;
			}
			_otherTarget = _target;
			if (retained && _glDisable is null)
			{
				var p = EglHelper.EglGetProcAddress("glDisable");
				_glDisable = p != IntPtr.Zero ? Marshal.GetDelegateForFunctionPointer<GlDisableDel>(p) : null;
			}
			// A new target gets a new native surface from the backend
			FrameBufferGpu.ResetSurface();
			// Single-sampled into the retained framebuffer: it is blitted 1:1, which needs no multisample resolve
			return _target = new DRMGLRenderTarget(width, height, retained ? 0 : _samples, retained ? _retained!.StencilBits : _stencil, _colorFormat, id);
		}

		// The GBM surface format is the app's choice, so the neutral format has to follow it: a FourCC beginning
		// with 'X' (XR24, XB24) has a padding byte where the others have alpha, and only then is an opaque wrap right.
		private static GraphicsColorFormat ToColorFormat(FramebufferHostBuilder.DRMFourCCColorFormat format)
			=> format.C1 == 'X' ? GraphicsColorFormat.Rgb888x : GraphicsColorFormat.Rgba8888;

		private sealed class DRMGLRenderTarget(int width, int height, int samples, int stencil, GraphicsColorFormat colorFormat, uint framebufferId) : IGLRenderTarget
		{
			public uint FramebufferId => framebufferId;
			public int Width => width;
			public int Height => height;
			public int SampleCount => samples;
			public int StencilBits => stencil;
			public GraphicsColorFormat ColorFormat => colorFormat;
			public void Dispose() { }
		}

		private uint CreateFbForBo(IntPtr bo)
		{
			if (bo == IntPtr.Zero)
				throw new ArgumentException("bo is 0");
			var data = LibDrm.gbm_bo_get_user_data(bo);
			if (data != IntPtr.Zero)
				return (uint)data.ToInt32();

			var w = LibDrm.gbm_bo_get_width(bo);
			var h = LibDrm.gbm_bo_get_height(bo);
			var stride = LibDrm.gbm_bo_get_stride(bo);
			var format = LibDrm.gbm_bo_get_format(bo);
			uint handle;
			if (_renderFd != -1)
			{
				// Buffer of the render device: import it into the display card through a dma-buf
				var prime = LibDrm.gbm_bo_get_fd(bo);
				if (prime < 0)
				{
					throw new InvalidOperationException($"{nameof(LibDrm.gbm_bo_get_fd)} failed");
				}
				var imported = LibDrm.drmPrimeFDToHandle(_card, prime, out handle);
				Libc.close(prime);
				if (imported != 0)
				{
					throw new InvalidOperationException($"{nameof(LibDrm.drmPrimeFDToHandle)} failed ({imported}, errno {Marshal.GetLastWin32Error()})");
				}
			}
			else
			{
				handle = LibDrm.gbm_bo_get_handle(bo).u32;
			}

			// prepare for the new ioctl call
			var handles = new uint[] { handle, 0, 0, 0 };
			var pitches = new uint[] { stride, 0, 0, 0 };
			var offsets = new uint[4];

			var ret = LibDrm.drmModeAddFB2(_card, w, h, format, handles, pitches,
				offsets, out var fbHandle, 0);
			if (ret != 0)
			{
				if (_renderFd != -1)
				{
					LibDrm.drmCloseBufferHandle(_card, handle);
				}
				throw new InvalidOperationException($"{nameof(LibDrm.drmModeAddFB2)} failed {ret}");
			}
			if (_renderFd != -1)
			{
				_importedHandles[fbHandle] = handle;
			}

			LibDrm.gbm_bo_set_user_data(bo, new IntPtr((int)fbHandle), OnBoFree);

			return fbHandle;
		}

		private void OnBoFree(IntPtr bo, IntPtr fbHandle)
		{
			LibDrm.drmModeRmFB(_card, fbHandle.ToInt32());
			if (_importedHandles.TryRemove((uint)fbHandle.ToInt32(), out var handle))
			{
				LibDrm.drmCloseBufferHandle(_card, handle);
			}
		}

		public override unsafe void Dispose()
		{
			if (_disposed)
			{
				return;
			}
			_disposed = true;
			if (DRMDisplayPower.Renderer == this)
			{
				DRMDisplayPower.Renderer = null;
			}
			BusyIndicator?.Dispose();
			FrameBufferGpu.Detach(this);
			WakePageFlipThread();
			if (_retained is not null)
			{
				// Its GL objects belong to this context, so they have to go while it is current
				using (MakeCurrent())
				{
					_retained.Dispose();
				}
			}

			if (_crtcRestored)
			{
				return;
			}
			_crtcRestored = true;

			try
			{
				var connectorId = _savedConnectorId;
				int restoreRes;
				if (_savedCrtc.mode_valid != 0 && connectorId != 0)
				{
					fixed (LibDrm.drmModeModeInfo* modePtr = &_savedCrtc.mode)
					{
						restoreRes = LibDrm.drmModeSetCrtc(_card, _crtc, _savedCrtc.buffer_id, _savedCrtc.x, _savedCrtc.y, &connectorId, 1, modePtr);
					}
				}
				else
				{
					// Nothing was driving the CRTC before us: disable it so the driver releases it.
					restoreRes = LibDrm.drmModeSetCrtc(_card, _crtc, 0, 0, 0, null, 0, null);
				}

				if (restoreRes != 0)
				{
					this.LogDebug()?.Debug($"{nameof(LibDrm.drmModeSetCrtc)} returned {restoreRes} while restoring the original CRTC state on exit.");
				}
			}
			catch (Exception e)
			{
				this.LogDebug()?.Debug($"Failed to restore the original CRTC state on exit: {e.Message}");
			}
		}

		[GeneratedRegex("card[0-9]+")]
		private static partial Regex DRMCardPathRegex();
	}
}
