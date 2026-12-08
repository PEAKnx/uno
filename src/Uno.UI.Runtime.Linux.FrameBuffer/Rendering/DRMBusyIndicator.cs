// Added by PEAKnx GmbH (2026), see https://github.com/PEAKnx/uno/commits/pnx/7.0.65
using System;
using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using System.Threading;
using Uno.Foundation.Logging;
using Uno.UI.Composition.Drawing;
using Uno.UI.Dispatching;
using Windows.Foundation;
using Color = Windows.UI.Color;

namespace Uno.UI.Runtime
{
	/// <summary>
	/// Busy indicator for a blocked UI thread on the DRM host. Layout, bindings and frame recording all run on the UI
	/// thread, so while it is busy (e.g. creating a page) no frame is recorded and app animations stand still. The
	/// render thread does not depend on it: it draws the last recorded frame again with a spinner on top (host overlay).
	/// An app that shows its own loading state can force it (<see cref="FrameBufferBusyIndicator"/>) and hide its
	/// spinner, so the two never alternate.
	/// Opt-in: UNO_FRAMEBUFFER_BUSY_INDICATOR=&lt;ms&gt; shows it when the UI thread did not answer for that long;
	/// UNO_FRAMEBUFFER_BUSY_INDICATOR_COLOR=#RRGGBB sets the arc color (a saturated color reads on light and dark pages).
	/// </summary>
	internal sealed class DRMBusyIndicator : IDisposable
	{
		private const string EnvironmentVariable = "UNO_FRAMEBUFFER_BUSY_INDICATOR";
		private const string ColorEnvironmentVariable = "UNO_FRAMEBUFFER_BUSY_INDICATOR_COLOR";
		private static readonly Color DefaultColor = Color.FromArgb(0xff, 0x00, 0x78, 0xd4);
		private static readonly Color TrackColor = Color.FromArgb(0xff, 0x66, 0x66, 0x6a);
		private const int FrameMs = 33;
		private const int ProbeMs = 50;
		// Stays on this long after the UI thread answered again (or the app stopped forcing it): a UI thread that is free
		// for a moment and blocked again right after would make it vanish and come back
		private const int LingerMs = 400;
		// One revolution of the arc
		private const int RevolutionMs = 1100;
		private const float SweepDegrees = 100;
		// Ring and stroke relative to the shorter side of the window. Drawn a little above the center like the app's
		// spinner above its text
		private const float RingRadius = 0.12f;
		private const float StrokeWidth = 0.025f;
		private const float CenterUp = 0.06f;

		private readonly long _delayTicks;
		private readonly Color _color;
		private readonly Action _requestRender;
		private readonly Func<bool> _displayOn;
		private readonly Thread _thread;
		private static volatile DRMBusyIndicator? s_current;
		private static volatile bool s_forced;
		private volatile bool _disposed;
		private volatile bool _showing;
		// Stopwatch ticks of the pending probe (0: none pending); written by the probe thread, cleared on the UI thread
		private long _probeSent;
		// Stopwatch ticks of the last moment it was busy or forced
		private long _lastBusy;

		private DRMBusyIndicator(int delayMs, Color color, Action requestRender, Func<bool> displayOn)
		{
			_delayTicks = delayMs * Stopwatch.Frequency / 1000;
			_color = color;
			_requestRender = requestRender;
			_displayOn = displayOn;
			_thread = new Thread(Run) { IsBackground = true, Name = "DRM busy indicator" };
		}

		/// <summary>The running indicator, null if it is not enabled or the host does not use the DRM renderer.</summary>
		internal static DRMBusyIndicator? Current => s_current;

		/// <summary>The app shows its own loading state: the indicator is shown whatever the UI thread does.</summary>
		internal static void SetForced(bool forced)
		{
			s_forced = forced;
			s_current?._requestRender();
		}

		/// <summary>True while the indicator is drawn on top of the frames.</summary>
		public bool IsShowing => _showing;

		/// <summary>Starts the indicator if enabled; null otherwise. <paramref name="requestRender"/> asks the render thread for a frame.</summary>
		public static DRMBusyIndicator? TryStart(Action requestRender, Func<bool> displayOn)
		{
			if (!int.TryParse(Environment.GetEnvironmentVariable(EnvironmentVariable), out var delayMs) || delayMs <= 0)
			{
				return null;
			}
			var color = TryParseColor(Environment.GetEnvironmentVariable(ColorEnvironmentVariable), out var parsed) ? parsed : DefaultColor;
			var indicator = new DRMBusyIndicator(delayMs, color, requestRender, displayOn);
			s_current = indicator;
			indicator._thread.Start();
			indicator.LogInfo()?.Info($"Busy indicator after {delayMs} ms of a blocked UI thread (drawn by the render thread).");
			return indicator;
		}

		/// <summary>Draws the indicator (host overlay: window coordinates, oriented and scaled like the content).</summary>
		/// <summary>The area <see cref="Draw"/> paints, with a margin for antialiasing.</summary>
		public static Rect GetBounds(Size windowSize)
		{
			var shorter = (float)Math.Min(windowSize.Width, windowSize.Height);
			var center = GetCenter(windowSize, shorter);
			var half = shorter * (RingRadius + StrokeWidth / 2) + 2;
			return new Rect(center.X - half, center.Y - half, 2 * half, 2 * half);
		}

		private static Vector2 GetCenter(Size windowSize, float shorter)
			=> new((float)windowSize.Width / 2f, (float)windowSize.Height / 2f - shorter * CenterUp);

		public void Draw(IDrawingSession session, Size windowSize)
		{
			if (!_showing)
			{
				return;
			}
			var shorter = (float)Math.Min(windowSize.Width, windowSize.Height);
			var center = GetCenter(windowSize, shorter);
			var stroke = shorter * StrokeWidth;
			var ring = shorter * RingRadius;
			var phase = Stopwatch.GetTimestamp() * 1000 / Stopwatch.Frequency % RevolutionMs * 360f / RevolutionMs;

			var factory = GeometryFactory.Current;
			// Track: full circle
			var track = factory.CreatePathBuilder();
			track.MoveTo(center + new Vector2(ring, 0));
			track.ArcTo(new Vector2(ring), 0, false, true, center - new Vector2(ring, 0));
			track.ArcTo(new Vector2(ring), 0, false, true, center + new Vector2(ring, 0));
			track.Close();
			using (var trackGeometry = track.Build())
			{
				session.StrokePath(trackGeometry, TrackColor, stroke);
			}

			// Arc with round ends, as a filled outline (the session has no stroke caps)
			float start = (phase - 90) * MathF.PI / 180f, end = (phase - 90 + SweepDegrees) * MathF.PI / 180f;
			float outer = ring + stroke / 2, inner = ring - stroke / 2, cap = stroke / 2;
			Vector2 At(float radius, float angle) => center + new Vector2(MathF.Cos(angle), MathF.Sin(angle)) * radius;
			var arc = factory.CreatePathBuilder();
			arc.MoveTo(At(outer, start));
			arc.ArcTo(new Vector2(outer), 0, false, true, At(outer, end));
			arc.ArcTo(new Vector2(cap), 0, false, true, At(inner, end));
			arc.ArcTo(new Vector2(inner), 0, false, false, At(inner, start));
			arc.ArcTo(new Vector2(cap), 0, false, true, At(outer, start));
			arc.Close();
			using var arcGeometry = arc.Build();
			session.DrawPath(arcGeometry, _color);
		}

		private void Run()
		{
			while (!_disposed)
			{
				var now = Stopwatch.GetTimestamp();
				var sent = Interlocked.Read(ref _probeSent);
				if (sent == 0)
				{
					Interlocked.Exchange(ref _probeSent, now);
					NativeDispatcher.Main.Enqueue(() => Interlocked.Exchange(ref _probeSent, 0), NativeDispatcherPriority.High);
				}

				var busy = (s_forced || (sent != 0 && now - sent >= _delayTicks)) && _displayOn();
				if (busy)
				{
					_lastBusy = now;
				}
				else if (_showing && _displayOn() && now - _lastBusy < LingerMs * Stopwatch.Frequency / 1000)
				{
					busy = true;
				}
				if (busy)
				{
					_showing = true;
					// A frame per step: the render thread draws the last recorded frame again, the UI thread is not involved
					_requestRender();
					Thread.Sleep(FrameMs);
				}
				else
				{
					if (_showing)
					{
						_showing = false;
						// One more frame without the indicator
						_requestRender();
					}
					Thread.Sleep(ProbeMs);
				}
			}
		}

		private static bool TryParseColor(string? text, out Color color)
		{
			color = default;
			if (text is not { Length: 7 } || text[0] != '#'
				|| !uint.TryParse(text.AsSpan(1), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var rgb))
			{
				return false;
			}
			color = Color.FromArgb(0xff, (byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);
			return true;
		}

		public void Dispose()
		{
			_disposed = true;
			if (ReferenceEquals(s_current, this))
			{
				s_current = null;
			}
			if (_thread.IsAlive)
			{
				_thread.Join(500);
			}
			_showing = false;
		}
	}

	/// <summary>
	/// The busy indicator of the DRM host (spinner drawn by the render thread) for apps that want it as their
	/// loading indication: while forced it is shown even though the UI thread is responsive, so the app can hide its own
	/// spinner and the two never alternate. Needs UNO_FRAMEBUFFER_BUSY_INDICATOR (it sets the delay for a blocked UI thread).
	/// </summary>
	public static class FrameBufferBusyIndicator
	{
		/// <summary>True if the indicator is enabled and drawn by the DRM renderer.</summary>
		public static bool IsAvailable => DRMBusyIndicator.Current is not null;

		/// <summary>Shows the indicator until it is switched off again (any thread); no effect when it is not available.</summary>
		public static void SetForced(bool forced) => DRMBusyIndicator.SetForced(forced);
	}
}
