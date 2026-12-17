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
        Assert.Equal(RunController.LeaveStep.Ask, RunController.NextLeaveStep(canLeave: true, asked: 0));
        Assert.Equal(RunController.LeaveStep.Ask, RunController.NextLeaveStep(canLeave: true, asked: 1));
    }

    [Fact]
    public void Asking_to_leave_does_not_go_on_for_ever()
    {
        Assert.Equal(
            RunController.LeaveStep.GivenUp,
            RunController.NextLeaveStep(canLeave: true, asked: RunController.MaxLeaveAttempts));
    }

    [Fact]
    public void A_character_the_game_is_holding_waits_rather_than_asks()
    {
        Assert.Equal(RunController.LeaveStep.HeldByGame, RunController.NextLeaveStep(canLeave: false, asked: 0));
    }
}
