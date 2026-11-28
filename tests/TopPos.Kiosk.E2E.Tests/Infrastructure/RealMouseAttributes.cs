using Xunit;

namespace TopPos.E2E.Tests.Infrastructure
{
	/// <summary>
	/// v4: E2E test sa pravim pritiskom (Home, dug pritisak). Windows: miš (FlaUI). Linux: dodir virtuelnog touchscreen-a
	/// (<see cref="UinputTouchscreen"/>); bez pristupa <c>/dev/uinput</c> se preskače bez pokretanja sesije.
	/// </summary>
	public sealed class RealMouseFactAttribute : SkippableFactAttribute
	{
		public RealMouseFactAttribute()
		{
			if (RealMouse.SkipReason is { } reason) {
				Skip = reason;
			}
		}
	}

	/// <inheritdoc cref="RealMouseFactAttribute"/>
	public sealed class RealMouseTheoryAttribute : SkippableTheoryAttribute
	{
		public RealMouseTheoryAttribute()
		{
			if (RealMouse.SkipReason is { } reason) {
				Skip = reason;
			}
		}
	}

	internal static class RealMouse
	{
		/// <summary>Null kad pravi pritisak radi (Windows; Linux sa pristupom /dev/uinput).</summary>
		public static string? SkipReason
			=> OperatingSystem.IsLinux() && UinputTouchscreen.UnavailableReason is { } reason
				? $"Pravi pritisak (Home, dug pritisak) na Linuxu: {reason}."
				: null;
	}
}