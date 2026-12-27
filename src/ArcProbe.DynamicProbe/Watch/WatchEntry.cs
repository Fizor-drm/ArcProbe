using ArcProbe.Domain.Addresses;

namespace ArcProbe.DynamicProbe.Watch;

public sealed record WatchEntry(Address3DS Address, string? SymbolName = null);
