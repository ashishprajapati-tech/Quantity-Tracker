using QuantityTracker.Core.Input;
using QuantityTracker.Core.Services;
using static QuantityTracker.Core.Input.KeyClassifier;

namespace QuantityTracker.Tests;

public class InputBufferTests
{
    private static readonly DateTime T0 = new(2026, 12, 18, 10, 0, 0, DateTimeKind.Utc);
    private int _ms;

    private InputBufferManager NewManager(int max = 9999, bool allowZero = false) =>
        new(new InMemorySettingsService(new AppSettings { MaxQuantity = max, AllowZero = allowZero }));

    private RawKeyEvent Down(ushort sc, bool e0 = false) => RawKeyEvent.Down(1, sc, e0, at: T0.AddMilliseconds(_ms += 40));
    private RawKeyEvent Up(ushort sc, bool e0 = false) => RawKeyEvent.Up(1, sc, e0, at: T0.AddMilliseconds(_ms += 40));

    private List<BufferResult> Type(InputBufferManager m, int device, string keys)
    {
        var results = new List<BufferResult>();
        foreach (var ch in keys)
        {
            ushort sc = ch switch
            {
                '\n' => SC_ENTER,
                'B' => SC_BACKSPACE,
                'C' => SC_ESC,
                '.' => SC_NPDECIMAL,
                '-' => SC_NPMINUS,
                _ => Core.Simulation.SimulatedKeyboardSource.DigitScanCode(ch),
            };
            var e0 = ch == '\n';
            results.Add(m.ProcessKey(device, Down(sc, e0)));
            m.ProcessKey(device, Up(sc, e0));
        }
        return results;
    }

    private static BufferResult Submit(List<BufferResult> r) => r.Single(x => x.Kind == BufferResultKind.Submit);

    // Test 1
    [Fact]
    public void Two_devices_typing_interleaved_do_not_mix_digits()
    {
        var m = NewManager();
        // A: 1 2 5, B: 4 0 - interleaved
        m.ProcessKey(1, Down(SC_NP1)); m.ProcessKey(1, Up(SC_NP1));
        m.ProcessKey(2, Down(SC_NP4)); m.ProcessKey(2, Up(SC_NP4));
        m.ProcessKey(1, Down(SC_NP2)); m.ProcessKey(1, Up(SC_NP2));
        m.ProcessKey(2, Down(SC_NP0)); m.ProcessKey(2, Up(SC_NP0));
        m.ProcessKey(1, Down(SC_NP5)); m.ProcessKey(1, Up(SC_NP5));

        var b = m.ProcessKey(2, Down(SC_ENTER, true));
        var a = m.ProcessKey(1, Down(SC_ENTER, true));

        Assert.Equal((BufferResultKind.Submit, 125), (a.Kind, a.Quantity));
        Assert.Equal((BufferResultKind.Submit, 40), (b.Kind, b.Quantity));
    }

    // Test 2
    [Fact]
    public void Fifteen_devices_interleaved_digit_by_digit()
    {
        var m = NewManager(max: 1_000_000);
        var expected = Enumerable.Range(1, 15).ToDictionary(d => d, d => (d * 137 % 9000 + 10).ToString());
        var maxLen = expected.Values.Max(v => v.Length);
        for (var pos = 0; pos < maxLen; pos++)
            foreach (var (dev, text) in expected)
                if (pos < text.Length)
                {
                    var sc = Core.Simulation.SimulatedKeyboardSource.DigitScanCode(text[pos]);
                    m.ProcessKey(dev, Down(sc));
                    m.ProcessKey(dev, Up(sc));
                }

        foreach (var (dev, text) in expected)
        {
            var r = m.ProcessKey(dev, Down(SC_ENTER, true));
            Assert.Equal(BufferResultKind.Submit, r.Kind);
            Assert.Equal(int.Parse(text), r.Quantity);
        }
    }

    // Test 3
    [Fact]
    public void Each_enter_is_a_separate_submission_and_same_value_can_repeat()
    {
        var m = NewManager();
        var guids = new List<Guid>();
        var quantities = new List<int>();
        foreach (var q in new[] { "10", "15", "20", "20" })
        {
            var s = Submit(Type(m, 1, q + "\n"));
            quantities.Add(s.Quantity);
            guids.Add(s.SubmissionGuid);
            m.CompleteSubmission(1, s.SubmissionGuid, persisted: true, null);
        }
        Assert.Equal([10, 15, 20, 20], quantities);
        Assert.Equal(4, guids.Distinct().Count());
        Assert.Equal("", m.GetSnapshot(1).Text);
    }

    [Fact]
    public void Next_entry_while_previous_save_is_in_flight_is_not_lost()
    {
        var m = NewManager();
        var first = Submit(Type(m, 1, "7\n"));
        var second = Submit(Type(m, 1, "8\n"));   // first save not completed yet
        Assert.Equal(8, second.Quantity);
        Assert.NotEqual(first.SubmissionGuid, second.SubmissionGuid);
        Assert.Equal(BufferResultKind.Rejected, Type(m, 1, "\n").Single().Kind); // a stray empty Enter creates nothing
        Assert.True(m.GetSnapshot(1).IsSaving);
        m.CompleteSubmission(1, first.SubmissionGuid, true, null);
        m.CompleteSubmission(1, second.SubmissionGuid, true, null);
        Assert.False(m.GetSnapshot(1).IsSaving);
    }

    [Fact]
    public void Failed_save_while_operator_typing_next_value_goes_to_unsaved_and_is_retried()
    {
        var m = NewManager();
        var first = Submit(Type(m, 1, "7\n"));
        Type(m, 1, "12");                                       // typing the next value
        Assert.False(m.CompleteSubmission(1, first.SubmissionGuid, false, null));
        Assert.Equal("12", m.GetSnapshot(1).Text);              // current typing untouched
        Assert.Equal(1, m.GetSnapshot(1).UnsavedCount);

        var retry = Assert.Single(m.BeginRetryUnsaved());
        Assert.Equal((first.SubmissionGuid, 7), (retry.SubmissionGuid, retry.Quantity));
        Assert.Equal(0, m.GetSnapshot(1).UnsavedCount);
    }

    [Fact]
    public void Disconnect_never_discards_a_restored_unsaved_value()
    {
        var m = NewManager();
        var s = Submit(Type(m, 1, "42\n"));
        Assert.True(m.CompleteSubmission(1, s.SubmissionGuid, false, null));
        Assert.Equal("", m.ResetDevice(1));
        Assert.Equal(1, m.GetSnapshot(1).UnsavedCount);
    }

    // Test 4
    [Fact]
    public void Held_key_autorepeat_produces_one_digit_and_held_enter_one_submission()
    {
        var m = NewManager();
        Assert.Equal(BufferResultKind.Changed, m.ProcessKey(1, Down(SC_NP3)).Kind);
        for (var i = 0; i < 10; i++) Assert.Equal(BufferResultKind.Autorepeat, m.ProcessKey(1, Down(SC_NP3)).Kind);
        m.ProcessKey(1, Up(SC_NP3));
        Assert.Equal("3", m.GetSnapshot(1).Text);

        Assert.Equal(BufferResultKind.Submit, m.ProcessKey(1, Down(SC_ENTER, true)).Kind);
        for (var i = 0; i < 10; i++) Assert.Equal(BufferResultKind.Autorepeat, m.ProcessKey(1, Down(SC_ENTER, true)).Kind);
    }

    [Fact]
    public void Lost_key_up_does_not_block_the_key_forever()
    {
        var m = NewManager();
        m.ProcessKey(1, RawKeyEvent.Down(1, SC_NP3, at: T0));
        // No key-up arrives; next press 3 seconds later must count.
        var r = m.ProcessKey(1, RawKeyEvent.Down(1, SC_NP3, at: T0.AddSeconds(3)));
        Assert.Equal(BufferResultKind.Changed, r.Kind);
        Assert.Equal("33", m.GetSnapshot(1).Text);
    }

    // Test 5
    [Fact]
    public void Backspace_and_clear()
    {
        var m = NewManager();
        Type(m, 1, "128B5");
        Assert.Equal("125", m.GetSnapshot(1).Text);
        Type(m, 1, "BBBB"); // more backspaces than characters
        Assert.Equal("", m.GetSnapshot(1).Text);
        Type(m, 1, "99C4");
        Assert.Equal("4", m.GetSnapshot(1).Text);
        Assert.Equal(4, Submit(Type(m, 1, "\n")).Quantity);
    }

    // Test 6
    [Theory]
    [InlineData("\n", QuantityValidator.EmptyInput)]
    [InlineData("0\n", "Zero is not allowed")]
    [InlineData("000\n", "Zero is not allowed")]
    [InlineData("12.5\n", "Decimal values are not allowed")]
    [InlineData("-5\n", "Negative values are not allowed")]
    [InlineData("5-\n", "Non-numeric input")]
    [InlineData("99999999999999\n", "Value is too large")]
    [InlineData("10000\n", "Exceeds the maximum allowed quantity (9999)")]
    public void Invalid_input_is_rejected_and_buffer_cleared(string keys, string reason)
    {
        var m = NewManager(max: 9999);
        var r = Type(m, 1, keys).Last();
        Assert.Equal(BufferResultKind.Rejected, r.Kind);
        Assert.Equal(reason, r.Reason);
        Assert.Equal("", m.GetSnapshot(1).Text);
    }

    [Fact]
    public void Leading_zeros_are_accepted_and_zero_allowed_when_configured()
    {
        Assert.Equal(7, Submit(Type(NewManager(), 1, "007\n")).Quantity);
        Assert.Equal(0, Submit(Type(NewManager(allowZero: true), 1, "0\n")).Quantity);
    }

    [Fact]
    public void Numlock_independent_scan_codes_and_vk_fallback()
    {
        var m = NewManager();
        // Same physical key with NumLock on (VK_NUMPAD1=0x61) and off (VK_END=0x23): scan code decides.
        m.ProcessKey(1, new RawKeyEvent(1, SC_NP1, 0, 0x61, T0));
        m.ProcessKey(1, new RawKeyEvent(1, SC_NP1, RawKeyEvent.RI_KEY_BREAK, 0x61, T0.AddMilliseconds(10)));
        m.ProcessKey(1, new RawKeyEvent(1, SC_NP1, 0, 0x23, T0.AddMilliseconds(20)));
        m.ProcessKey(1, new RawKeyEvent(1, SC_NP1, RawKeyEvent.RI_KEY_BREAK, 0x23, T0.AddMilliseconds(30)));
        // A device reporting no scan code: VK fallback
        m.ProcessKey(1, new RawKeyEvent(1, 0, 0, 0x65 /* VK_NUMPAD5 */, T0.AddMilliseconds(40)));
        Assert.Equal("115", m.GetSnapshot(1).Text);
        // Main Enter (no E0) also submits
        Assert.Equal(115, m.ProcessKey(1, new RawKeyEvent(1, SC_ENTER, 0, 0x0D, T0.AddMilliseconds(50))).Quantity);
    }

    // Test 8 (buffer side)
    [Fact]
    public void Failed_save_restores_buffer_and_retry_reuses_the_same_guid()
    {
        var m = NewManager();
        var s = Submit(Type(m, 1, "42\n"));
        Assert.Equal("", m.GetSnapshot(1).Text);

        m.CompleteSubmission(1, s.SubmissionGuid, persisted: false, "NOT SAVED");
        var snap = m.GetSnapshot(1);
        Assert.Equal("42", snap.Text);
        Assert.True(snap.HasUnsavedRetry);

        var retry = Submit(Type(m, 1, "\n"));
        Assert.Equal(s.SubmissionGuid, retry.SubmissionGuid);
        Assert.Equal(42, retry.Quantity);
    }

    [Fact]
    public void Editing_a_failed_value_gets_a_new_guid()
    {
        var m = NewManager();
        var s = Submit(Type(m, 1, "42\n"));
        m.CompleteSubmission(1, s.SubmissionGuid, false, null);
        var edited = Submit(Type(m, 1, "B3\n"));
        Assert.Equal(43, edited.Quantity);
        Assert.NotEqual(s.SubmissionGuid, edited.SubmissionGuid);
    }

    // Test 9 (buffer side)
    [Fact]
    public void Reset_on_disconnect_discards_partial_input_only_for_that_device()
    {
        var m = NewManager();
        Type(m, 1, "12");
        Type(m, 2, "34");
        Assert.Equal("12", m.ResetDevice(1));
        Assert.Equal("", m.GetSnapshot(1).Text);
        Assert.Equal("34", m.GetSnapshot(2).Text);
    }

    [Fact]
    public void Concurrent_threads_on_different_devices_are_isolated()
    {
        var m = NewManager(max: int.MaxValue);
        var results = new System.Collections.Concurrent.ConcurrentBag<(int Dev, int Qty)>();
        Parallel.For(1, 16, dev =>
        {
            var t = T0;
            for (var round = 0; round < 200; round++)
            {
                var text = (dev * 1000 + round).ToString();
                foreach (var ch in text)
                {
                    var sc = Core.Simulation.SimulatedKeyboardSource.DigitScanCode(ch);
                    m.ProcessKey(dev, RawKeyEvent.Down(dev, sc, at: t = t.AddMilliseconds(30)));
                    m.ProcessKey(dev, RawKeyEvent.Up(dev, sc, at: t = t.AddMilliseconds(30)));
                }
                var r = m.ProcessKey(dev, RawKeyEvent.Down(dev, SC_ENTER, true, at: t = t.AddMilliseconds(30)));
                m.ProcessKey(dev, RawKeyEvent.Up(dev, SC_ENTER, true, at: t = t.AddMilliseconds(30)));
                results.Add((dev, r.Quantity));
                m.CompleteSubmission(dev, r.SubmissionGuid, true, null);
            }
        });
        Assert.Equal(15 * 200, results.Count);
        Assert.All(results, r => Assert.Equal(r.Dev, r.Qty / 1000));
    }
}
