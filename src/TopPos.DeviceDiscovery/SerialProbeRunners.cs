using System.Diagnostics;
using System.Reflection;
using System.Text;
using Microsoft.Extensions.Logging;
using TopPos.Kiosk;

namespace TopPos.DeviceDiscovery
{
	public enum SerialProbeResult
	{
		Found,
		NotFound,
		/// <summary>Proba nije završila u roku (podproces je ugašen).</summary>
		TimedOut,
		/// <summary>Proba nije izvršena (greška probe ili podprocesa); druga brzina ili vrsta probe može da uspe.</summary>
		Failed,
		/// <summary>Port se ne otvara (ne postoji, zauzet, bez prava): ostale probe na njemu se preskaču.</summary>
		PortUnavailable,
	}

	/// <summary>Ishod probe i njen dnevnik (izlaz podprocesa) za log detekcije.</summary>
	public sealed record SerialProbeOutcome(SerialProbeResult Result, string Output);

	public interface ISerialProbeRunner
	{
		Task<SerialProbeOutcome> RunAsync(SerialProbeRequest request, CancellationToken cancellationToken);
	}

	/// <summary>
	/// Svaka proba u svom podprocesu istog programa (<c>--detect-probe</c>), koji se gasi posle roka. ECR biblioteka drži stanje u
	/// statičkim poljima i na uređaju koji odgovara ne-ACK bajtovima piše u nedogled (otkazivanje je ne prekida); kraj procesa
	/// oslobađa i port koji takva proba drži. Izlazni kod podprocesa: 0 nađen, 1 nije, 2 greška, 3 port se ne otvara.
	/// </summary>
	public sealed class ProcessSerialProbeRunner(string fileName, IReadOnlyList<string> leadingArguments, Func<SerialProbeKind, TimeSpan> deadline)
		: ISerialProbeRunner
	{
		/// <summary>Podproces je ovaj isti program; pod <c>dotnet TopPos.Kiosk.dll</c> (razvoj) domaćin dobija i ulazni sklop.</summary>
		public static ProcessSerialProbeRunner ForCurrentProcess()
		{
			string processPath = Environment.ProcessPath ?? throw new InvalidOperationException("Putanja programa nije poznata.");
			IReadOnlyList<string> leading = Path.GetFileNameWithoutExtension(processPath).Equals("dotnet", StringComparison.OrdinalIgnoreCase)
												? [Assembly.GetEntryAssembly()?.Location ?? throw new InvalidOperationException("Ulazni sklop nije poznat.")]
												: [];
			return new ProcessSerialProbeRunner(processPath, leading, SerialProbes.Deadline);
		}

		public async Task<SerialProbeOutcome> RunAsync(SerialProbeRequest request, CancellationToken cancellationToken)
		{
			var startInfo = new ProcessStartInfo(fileName) {
				UseShellExecute = false,
				RedirectStandardOutput = true,
				RedirectStandardError = true,
				CreateNoWindow = true,
			};
			foreach (string argument in leadingArguments.Concat(DetectionCommandLine.ProbeArguments(request, Environment.ProcessId))) {
				startInfo.ArgumentList.Add(argument);
			}

			var output = new StringBuilder();
			using var process = new Process { StartInfo = startInfo };
			process.OutputDataReceived += (_, e) => Append(output, e.Data);
			process.ErrorDataReceived += (_, e) => Append(output, e.Data);
			try {
				process.Start();
			}
			catch (Exception ex) {
				return new SerialProbeOutcome(SerialProbeResult.Failed, $"Pokretanje probe nije uspelo: {ex.Message}");
			}
			process.BeginOutputReadLine();
			process.BeginErrorReadLine();

			// WaitForExitAsync čeka i kraj preusmerenog izlaza; proces koji je izašao, a čiji izlaz drži neko drugi (potomak), ne sme
			// da zadrži detekciju (i bravu kioska): i čekanje posle ubijanja i čekanje izlaza imaju rok.
			// Ubijena proba ne skine isključivost porta (.NET otvara sa TIOCEXCL, zatvaranje je skida): pravi port (ttyS, ttyUSB)
			// je kernel oslobađa sa poslednjim zatvaranjem, a pty par simulatora ostaje zauzet dok mu je master otvoren (E2E na
			// Kiosk3 1.12.2026: dalje probe na tom pty-ju — „port se ne otvara“).
			using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
			timeout.CancelAfter(deadline(request.Kind));
			try {
				await process.WaitForExitAsync(timeout.Token);
			}
			catch (OperationCanceledException) {
				if (!process.HasExited) {
					try {
						process.Kill(entireProcessTree: true);
					}
					catch (InvalidOperationException) {
						// završio je u međuvremenu
					}
				}
				process.WaitForExit(__outputDrain);
				cancellationToken.ThrowIfCancellationRequested();
				if (!process.HasExited) {
					return new SerialProbeOutcome(SerialProbeResult.Failed, Text(output) + "Podproces probe ne može da se ugasi.");
				}
				return new SerialProbeOutcome(SerialProbeResult.TimedOut, Text(output));
			}
			var result = process.ExitCode switch {
				0 => SerialProbeResult.Found,
				1 => SerialProbeResult.NotFound,
				DetectionProgram.ExitPortUnavailable => SerialProbeResult.PortUnavailable,
				_ => SerialProbeResult.Failed,
			};
			return new SerialProbeOutcome(result, Text(output));
		}

		private static readonly TimeSpan __outputDrain = TimeSpan.FromSeconds(5);

		private static void Append(StringBuilder output, string? line)
		{
			if (line == null) {
				return;
			}
			lock (output) {
				output.AppendLine(line);
			}
		}

		private static string Text(StringBuilder output)
		{
			lock (output) {
				return output.ToString();
			}
		}
	}

	/// <summary>
	/// Probe u istom procesu, za testove sa simulatorima: proba koja ne završi u roku ostaje da visi u pozadini (zato produkcija
	/// koristi <see cref="ProcessSerialProbeRunner"/>).
	/// </summary>
	public sealed class InProcessSerialProbeRunner(AppConfiguration? configuration, ILogger? logger, Func<SerialProbeKind, TimeSpan> deadline)
		: ISerialProbeRunner
	{
		public async Task<SerialProbeOutcome> RunAsync(SerialProbeRequest request, CancellationToken cancellationToken)
		{
			var probe = Task.Run(() => SerialProbes.RunAsync(request, configuration, logger, cancellationToken), cancellationToken);
			var finished = await Task.WhenAny(probe, Task.Delay(deadline(request.Kind), cancellationToken));
			cancellationToken.ThrowIfCancellationRequested();
			if (finished != probe) {
				return new SerialProbeOutcome(SerialProbeResult.TimedOut, "");
			}
			try {
				return new SerialProbeOutcome(await probe ? SerialProbeResult.Found : SerialProbeResult.NotFound, "");
			}
			catch (SerialPortUnavailableException ex) {
				return new SerialProbeOutcome(SerialProbeResult.PortUnavailable, ex.Message);
			}
			catch (Exception ex) {
				return new SerialProbeOutcome(SerialProbeResult.Failed, ex.Message);
			}
		}
	}
}