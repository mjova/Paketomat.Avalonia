namespace TopPos.LockController
{
	/// <summary>
	/// Stanje svih vrata iz poslednjeg kruga <see cref="DoorWatcher"/> (<see cref="DoorWatcher.GetDoorStatesSnapshot"/>).
	/// <see cref="IsOpenByDoor"/>: <c>true</c> otvorena, <c>false</c> zatvorena, <c>null</c> nepoznato (modul ne odgovara ili je
	/// status poništen posle otvaranja van DoorWatcher-a). <see cref="ReadAtUtc"/> je vreme najstarijeg čitanja modula u snimku.
	/// </summary>
	public sealed record DoorStatesSnapshot(DateTimeOffset ReadAtUtc, IReadOnlyDictionary<int, bool?> IsOpenByDoor);
}