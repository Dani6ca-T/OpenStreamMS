using OpenStreamMS.Services.Hud;
using Xunit;

namespace OpenStreamMS.Tests;

/// <summary>
/// El HUD lee los puertos XInput con mando en cada vuelta y los vacíos solo cada
/// <see cref="XInputSlotSchedule.EmptyProbeMs"/>: leer un puerto vacío cuesta unas cien veces más.
/// </summary>
public class XInputSlotScheduleTests
{
    [Fact]
    public void Every_slot_is_read_on_the_first_round()
    {
        var s = new XInputSlotSchedule();
        for (int i = 0; i < XInputSlotSchedule.Slots; i++)
            Assert.True(s.ShouldRead(i, 1000));
    }

    [Fact]
    public void A_slot_with_a_pad_is_read_every_round()
    {
        var s = new XInputSlotSchedule();
        s.Report(0, connected: true, now: 1000);
        Assert.True(s.ShouldRead(0, 1040));
        Assert.True(s.ShouldRead(0, 1080));
    }

    [Fact]
    public void An_empty_slot_waits_before_it_is_read_again()
    {
        var s = new XInputSlotSchedule();
        s.Report(1, connected: false, now: 1000);
        Assert.False(s.ShouldRead(1, 1040));
        Assert.False(s.ShouldRead(1, 1000 + XInputSlotSchedule.EmptyProbeMs - 1));
        Assert.True(s.ShouldRead(1, 1000 + XInputSlotSchedule.EmptyProbeMs));
    }

    [Fact]
    public void A_pad_that_goes_away_stops_being_read_every_round()
    {
        var s = new XInputSlotSchedule();
        s.Report(2, connected: true, now: 1000);
        s.Report(2, connected: false, now: 1040);
        Assert.False(s.ShouldRead(2, 1080));
        Assert.True(s.ShouldRead(2, 1040 + XInputSlotSchedule.EmptyProbeMs));
    }

    [Fact]
    public void A_device_change_reads_the_empty_slots_right_away()
    {
        var s = new XInputSlotSchedule();
        s.Report(3, connected: false, now: 1000);
        Assert.False(s.ShouldRead(3, 1040));
        s.ProbeAllNow();
        Assert.True(s.ShouldRead(3, 1040));
    }

    [Fact]
    public void With_four_empty_slots_a_minute_reads_each_one_thirty_times_not_fifteen_hundred()
    {
        var s = new XInputSlotSchedule();
        int reads = 0;
        for (long now = 0; now < 60_000; now += 40)   // el temporizador del HUD: cada 40 ms
            for (int i = 0; i < XInputSlotSchedule.Slots; i++)
                if (s.ShouldRead(i, now)) { reads++; s.Report(i, connected: false, now); }
        Assert.Equal(XInputSlotSchedule.Slots * 30, reads);
    }
}
