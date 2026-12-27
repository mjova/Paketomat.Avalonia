using TopPos.DeviceDiscovery;
using Xunit;

namespace TopPos.Kiosk.Tests
{
	public sealed class SerialDevicePathTests : IDisposable
	{
		private readonly string _dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"toppos-serialpath-{Guid.NewGuid():N}")).FullName;

		public void Dispose()
		{
			if (Directory.Exists(_dir)) {
				Directory.Delete(_dir, recursive: true);
			}
		}

		[Fact]
		public void Plain_path_is_returned_as_is()
		{
			string tty = Path.Combine(_dir, "ttyUSB0");
			File.WriteAllText(tty, "");
			Assert.Equal(tty, SerialDevicePath.Resolve(tty));
		}

		[Fact]
		public void Missing_port_is_returned_as_is()
		{
			string missing = Path.Combine(_dir, "nema", "ttyUSB9");
			Assert.Equal(missing, SerialDevicePath.Resolve(missing));
		}

		[Fact]
		public void Windows_port_name_is_returned_as_is()
			=> Assert.Equal("COM3", SerialDevicePath.Resolve("COM3"));

		[LinuxFact]
		public void Chain_of_links_resolves_to_final_device()
		{
			string tty = Path.Combine(_dir, "ttyUSB1");
			File.WriteAllText(tty, "");
			string byPath = Path.Combine(_dir, "by-path");
			string byId = Path.Combine(_dir, "by-id");
			File.CreateSymbolicLink(byPath, "ttyUSB1");
			File.CreateSymbolicLink(byId, "by-path");

			Assert.Equal(tty, SerialDevicePath.Resolve(byId));
		}

		[LinuxFact]
		public void Link_to_unplugged_device_resolves_to_its_target_name()
		{
			// by-id ostaje dok udev ne počisti; cilj ne postoji, ali ime cilja i dalje razlikuje uređaje
			string byId = Path.Combine(_dir, "by-id");
			File.CreateSymbolicLink(byId, "ttyUSB7");

			Assert.Equal(Path.Combine(_dir, "ttyUSB7"), SerialDevicePath.Resolve(byId));
		}
	}
}