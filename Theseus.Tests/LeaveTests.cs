using Theseus.Services.Duty;
using Theseus.Services.Run;

namespace Theseus.Tests;

public class LeaveTests
{
    private static readonly DutyRunKey Burn = new(1173, 585, 0);

    [Fact]
    public void A_cleared_duty_a_run_was_started_in_may_be_left()
    {
        Assert.True(RunController.MayLeave(DutyPhase.Completed, Burn, Burn));
    }

    [Fact]
    public void A_cleared_duty_nobody_started_a_run_in_is_left_alone()
    {
        // An ocean fishing voyage, as the log had it on 2026-12-06: the game reported it cleared,
        // Theseus had never been asked to do anything there, and it left eight seconds later.
        var voyage = new DutyRunKey(900, 63005, 0);

        Assert.False(RunController.MayLeave(DutyPhase.Completed, voyage, drove: null));
    }

    [Fact]
    public void A_run_in_another_duty_is_no_claim_on_this_one()
    {
        var voyage = new DutyRunKey(900, 63005, 0);

        Assert.False(RunController.MayLeave(DutyPhase.Completed, voyage, drove: Burn));
    }

    [Theory]
    [InlineData(DutyPhase.Waiting)]
    [InlineData(DutyPhase.InProgress)]
    [InlineData(DutyPhase.Outside)]
    public void A_duty_that_is_not_cleared_is_never_left(DutyPhase phase)
    {
        // The explorer running out of places to go used to leave from here: behind the entrance
        // barrier, before the duty had commenced, with nothing cleared.
        Assert.False(RunController.MayLeave(phase, Burn, Burn));
    }

    [Fact]
    public void A_leave_the_game_did_not_act_on_is_asked_for_again()
    {
        // Asked once and never again, a leave the game swallowed left the character standing in a
        // cleared dungeon with "Leaving the duty." on its status line for as long as nobody looked.
        Assert.Equal(RunController.LeaveStep.Ask, RunController.NextLeaveStep(leaveWhenComplete: true, canLeave: true, asked: 0));
        Assert.Equal(RunController.LeaveStep.Ask, RunController.NextLeaveStep(leaveWhenComplete: true, canLeave: true, asked: 1));
    }

    [Fact]
    public void A_run_another_plugin_asked_for_leaves_whatever_the_setting_says()
    {
        // A seal farm in Mistwake, two characters: one left after the chest, the other stood there.
        // The farm waits for the character outside, so a setting left off stranded it for good.
        Assert.True(RunController.LeaveWanted(leaveWhenComplete: false, startedByPlugin: true));
        Assert.True(RunController.LeaveWanted(leaveWhenComplete: true, startedByPlugin: false));
    }

    [Fact]
    public void A_run_the_player_started_stays_in_when_the_setting_is_off()
    {
        Assert.False(RunController.LeaveWanted(leaveWhenComplete: false, startedByPlugin: false));
    }

    [Fact]
    public void Asking_to_leave_does_not_go_on_for_ever()
    {
        Assert.Equal(
            RunController.LeaveStep.GivenUp,
            RunController.NextLeaveStep(leaveWhenComplete: true, canLeave: true, asked: RunController.MaxLeaveAttempts));
    }

    [Fact]
    public void A_character_kept_in_by_its_own_setting_is_told_apart_from_one_the_game_is_holding()
    {
        // Two characters in one cleared dungeon, one gone and one standing there: which of the two
        // reasons it is has to be something the log says, not something to work out.
        Assert.Equal(RunController.LeaveStep.HeldBySetting, RunController.NextLeaveStep(leaveWhenComplete: false, canLeave: true, asked: 0));
        Assert.Equal(RunController.LeaveStep.HeldByGame, RunController.NextLeaveStep(leaveWhenComplete: true, canLeave: false, asked: 0));
    }
}
