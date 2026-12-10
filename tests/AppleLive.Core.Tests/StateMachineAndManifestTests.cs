using AppleLive.Core.Domain;
using AppleLive.Core.Models;
using Xunit;

namespace AppleLive.Core.Tests;

public sealed class StateMachineAndManifestTests
{
    [Fact]
    public void ImportStateMachine_NeverMarksIncompleteLivePhotoAsSucceeded()
    {
        Assert.Equal(
            JobItemStatus.AwaitingPartner,
            ImportStateMachine.ResolveLivePhotoGroupStatus(true, true, true, false, false));

        Assert.Equal(
            JobItemStatus.AwaitingPartner,
            ImportStateMachine.ResolveLivePhotoGroupStatus(true, true, false, false, false));

        Assert.Equal(
            JobItemStatus.Succeeded,
            ImportStateMachine.ResolveLivePhotoGroupStatus(true, true, true, true, false));

        Assert.Equal(
            JobItemStatus.Cancelled,
            ImportStateMachine.ResolveLivePhotoGroupStatus(true, true, true, false, true));
    }

    [Fact]
    public void RestoreStateMachine_RequiresExplicitSucceededReceipt()
    {
        Assert.False(RestoreStateMachine.CanMarkSucceeded(JobItemStatus.AwaitingPhoneConfirmation, null));
        Assert.Equal(JobItemStatus.NeedsReview, RestoreStateMachine.MapReceiptStatus(null));
        Assert.Equal(JobItemStatus.Failed, RestoreStateMachine.MapReceiptStatus("failed"));

        var okReceipt = new RestoreReceiptItem(Guid.NewGuid(), "succeeded", "PHASSET-1", null, null);
        Assert.True(RestoreStateMachine.CanMarkSucceeded(JobItemStatus.AwaitingPhoneConfirmation, okReceipt));
    }

    [Fact]
    public void RestoreManifestValidator_RejectsPathTraversalAndIncompleteLivePhoto()
    {
        var validSha = new string('a', 64);
        var manifest = new RestoreManifest(
            1,
            Guid.NewGuid(),
            DateTimeOffset.UtcNow,
            1000,
            [
                new RestoreManifestItem(
                    Guid.NewGuid(),
                    Guid.NewGuid(),
                    "LivePhoto",
                    DateTimeOffset.UtcNow,
                    [
                        new RestoreManifestFile("photo", "../escape/IMG.HEIC", "IMG.HEIC", 500, validSha)
                    ])
            ]);

        var res = RestoreManifestValidator.Validate(manifest);
        Assert.False(res.IsValid);
        Assert.Contains(res.Errors, e => e.Contains("pairedVideo"));
        Assert.Contains(res.Errors, e => e.Contains("非法归档路径"));
    }
}
