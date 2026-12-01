namespace TopPos.Platform
{
	/// <summary>
	/// Serijski port uređaja za detekciju (<c>--detect</c>). <paramref name="Path"/> je ime koje ide u konfiguraciju: na Linuxu
	/// stabilno ime iz <c>/dev/serial/by-id</c> kad postoji (USB adapter dobija <c>ttyUSB0</c> ili <c>ttyUSB1</c> po redosledu
	/// prijave), inače <c>/dev/ttyS0</c>; na Windows-u <c>COM3</c>. <paramref name="Device"/> je stvarni uređaj
	/// (<c>/dev/ttyUSB0</c>), <paramref name="Kind"/> vrsta porta: <c>uart</c> (RS232 na ploči), <c>usb</c> ili <c>com</c> (Windows).
	/// </summary>
	public sealed record SerialPortInfo(string Path, string Device, string Kind);
}