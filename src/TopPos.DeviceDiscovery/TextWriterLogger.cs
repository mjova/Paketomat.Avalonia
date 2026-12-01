using System.Globalization;
using Microsoft.Extensions.Logging;

namespace TopPos.DeviceDiscovery
{
	/// <summary>Log probe u podprocesu: redovi na standardnu grešku, koju roditelj prepisuje u log detekcije.</summary>
	internal sealed class TextWriterLogger(TextWriter writer) : ILogger
	{
		public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

		public bool IsEnabled(LogLevel logLevel) => logLevel != LogLevel.None;

		public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
		{
			string time = DateTime.Now.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture);
			lock (writer) {
				writer.WriteLine($"{time} [{logLevel}] {formatter(state, exception)}");
				if (exception != null) {
					writer.WriteLine(exception);
				}
			}
		}
	}
}