using QuantityTracker.Contracts;

namespace QuantityTracker.CentralClient;

/// <summary>One room on the live board. Count and quantity are known only for rooms in the viewer's scope.</summary>
public sealed record BoardRoom(int RoomId, string Name, int RegionId, bool InScope, bool Online, int Pending, int Stations, int Count, long Quantity)
{
    /// <summary>An offline room with station PCs blocks Submit (US07 AC01).</summary>
    public bool Blocking => Stations > 0 && !Online;
}

/// <summary>What the live trade screen shows at one moment (US05).</summary>
public sealed record BoardView(
    int TradeGroupId, string Name, string HomeTimeZoneId, bool CanControl, LiveTrade? OpenTrade, long LastSequence,
    LiveTotals Mine, LiveTotals Other, IReadOnlyList<BoardRoom> Rooms, IReadOnlyList<LiveEntry> Recent, SubmittedTrade? LastSubmitted)
{
    /// <summary>The one total of the live trade: the viewer's rooms plus every other room in the trade (DEC-016).</summary>
    public LiveTotals Total => new(Mine.Count + Other.Count, Mine.Quantity + Other.Quantity);
    public IReadOnlyList<string> OfflineRooms => Rooms.Where(r => r.Blocking).Select(r => r.Name).ToList();
}

/// <summary>
/// The client's copy of one trade group's live trade, built from the hub's snapshot and events (WP08, US05). Entries carry
/// the group's gapless sequence: one already seen is ignored (it can arrive twice around Watch), and a jump means one was
/// missed, so the caller fetches the entries after <see cref="LastSequence"/> and adds them. Events that arrive before the
/// snapshot are kept and replayed onto it. Thread-safe: hub events and the screen may call it from different threads.
/// </summary>
public sealed class LiveTradeBoard(int tradeGroupId)
{
    public const int RecentLimit = 200;

    private readonly object _gate = new();
    private readonly List<Action> _early = [];
    private readonly List<LiveEntry> _mine = [];
    private readonly List<LiveEntry> _other = [];
    private readonly Dictionary<int, LiveRoom> _rooms = [];
    private LiveSnapshot? _snapshot;
    private LiveTrade? _open;
    private LiveTotals _otherAtSnapshot = new(0, 0);
    private long _otherBaseTradeId;
    private SubmittedTrade? _lastSubmitted;
    private long _last;
    private bool _gap; // set while replaying early events

    public int TradeGroupId { get; } = tradeGroupId;
    public bool IsLoaded { get { lock (_gate) return _snapshot is not null; } }
    public long LastSequence { get { lock (_gate) return _last; } }

    /// <summary>Starts from a snapshot and replays what arrived before it. True if a gap must be filled.</summary>
    public bool Load(LiveSnapshot s)
    {
        if (s.TradeGroupId != TradeGroupId) throw new ArgumentException("Snapshot of another trade group.", nameof(s));
        lock (_gate)
        {
            _snapshot = s;
            _open = s.OpenTrade;
            _last = s.LastSequence;
            _mine.Clear();
            _mine.AddRange(s.Entries);
            _other.Clear();
            _otherAtSnapshot = s.OtherRooms;
            _otherBaseTradeId = s.OpenTrade?.Id ?? 0;
            _rooms.Clear();
            foreach (var r in s.Rooms) _rooms[r.RoomId] = r;
            var replay = _early.ToList();
            _early.Clear();
            _gap = false;
            foreach (var a in replay) a();
            return _gap;
        }
    }

    /// <summary>Adds entries in sequence order. True if one is missing before them: fetch from <see cref="LastSequence"/> and add again.</summary>
    public bool AddEntries(IEnumerable<LiveEntry> entries)
    {
        var list = entries.Where(e => e.TradeGroupId == TradeGroupId).OrderBy(e => e.Sequence).ToList();
        lock (_gate)
        {
            if (_snapshot is null)
            {
                _early.Add(() => _gap |= AddLocked(list));
                return false;
            }
            return AddLocked(list);
        }
    }

    private bool AddLocked(List<LiveEntry> list)
    {
        foreach (var e in list)
        {
            if (e.Sequence <= _last) continue;          // seen already
            if (e.Sequence > _last + 1) return true;    // one missing: stop here and fetch
            _last = e.Sequence;
            if (_open is not null && e.TradeId < _open.Id) continue; // belongs to a submitted trade
            (e.Other ? _other : _mine).Add(e);
        }
        return false;
    }

    /// <summary>A trade was submitted and the next one opened (US06 AC03).</summary>
    public void ApplyTrade(TradeChanged t)
    {
        if (t.TradeGroupId != TradeGroupId) return;
        lock (_gate)
        {
            if (_snapshot is null)
            {
                _early.Add(() => ApplyTradeLocked(t));
                return;
            }
            ApplyTradeLocked(t);
        }
    }

    private void ApplyTradeLocked(TradeChanged t)
    {
        if (_open is not null && t.OpenTrade.Id < _open.Id) return; // stale
        _lastSubmitted = t.Submitted;
        _open = t.OpenTrade;
        _last = Math.Max(_last, t.LastSequence); // later entries belong to the new trade
        _mine.RemoveAll(e => e.TradeId < t.OpenTrade.Id);
        _other.RemoveAll(e => e.TradeId < t.OpenTrade.Id);
        if (_otherBaseTradeId < t.OpenTrade.Id) _otherAtSnapshot = new LiveTotals(0, 0);
    }

    public void ApplyRoomStatus(RoomStatus s)
    {
        if (s.TradeGroupId != TradeGroupId) return;
        lock (_gate)
        {
            if (_snapshot is null)
            {
                _early.Add(() => ApplyRoomLocked(s));
                return;
            }
            ApplyRoomLocked(s);
        }
    }

    private void ApplyRoomLocked(RoomStatus s)
    {
        if (_rooms.TryGetValue(s.RoomId, out var r)) _rooms[s.RoomId] = r with { Online = s.Online, Pending = s.Pending };
    }

    public BoardView? View()
    {
        lock (_gate)
        {
            if (_snapshot is not { } s) return null;
            var openId = _open?.Id;
            var mine = _mine.Where(e => e.TradeId == openId).ToList();
            var other = _other.Where(e => e.TradeId == openId).ToList();
            var otherTotals = new LiveTotals(_otherAtSnapshot.Count + other.Count, _otherAtSnapshot.Quantity + other.Sum(e => (long)e.Quantity));
            var byRoom = mine.GroupBy(e => e.RoomId ?? 0).ToDictionary(g => g.Key, g => (Count: g.Count(), Quantity: g.Sum(e => (long)e.Quantity)));
            var rooms = _rooms.Values
                .OrderByDescending(r => r.InScope).ThenBy(r => r.Name, StringComparer.CurrentCultureIgnoreCase)
                .Select(r =>
                {
                    var t = byRoom.GetValueOrDefault(r.RoomId);
                    return new BoardRoom(r.RoomId, r.Name, r.RegionId, r.InScope, r.Online, r.Pending, r.Stations, t.Count, t.Quantity);
                }).ToList();
            var recent = mine.OrderByDescending(e => e.Sequence).Take(RecentLimit).ToList();
            return new BoardView(s.TradeGroupId, s.Name, s.HomeTimeZoneId, s.CanControl, _open, _last,
                new LiveTotals(mine.Count, mine.Sum(e => (long)e.Quantity)), otherTotals, rooms, recent, _lastSubmitted);
        }
    }
}
