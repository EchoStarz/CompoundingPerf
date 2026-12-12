using CompoundingPerf.Features;
using SPTarkov.Server.Core.Models.Common;
using SPTarkov.Server.Core.Models.Eft.Profile;
using SPTarkov.Server.Core.Models.Spt.Dialog;
using Xunit;

namespace CompoundingPerf.Tests;

[Collection("DirtyTrackerSerial")] // static state — keep these off the parallel test runner
public class ProfileDirtyTrackerTests
{
    private static MongoId NewSession() => new MongoId(Guid.NewGuid().ToString("N")[..24]);

    public ProfileDirtyTrackerTests()
    {
        ProfileDirtyTracker.IsEnabled = true;
        ProfileDirtyTracker.ForceSaveIntervalSeconds = 60;
    }

    [Fact]
    public void Never_skips_before_first_real_save()
    {
        var s = NewSession();
        // No save has happened yet — must not skip even though session is clean.
        Assert.False(ProfileDirtyTracker.MaySkipSave(s));
    }

    [Fact]
    public void Skips_when_clean_and_recent()
    {
        var s = NewSession();
        ProfileDirtyTracker.OnRealSaveStarting(s);
        Assert.True(ProfileDirtyTracker.MaySkipSave(s));
    }

    [Fact]
    public void Mutating_request_blocks_skip_until_next_real_save()
    {
        var s = NewSession();
        ProfileDirtyTracker.OnRealSaveStarting(s);

        ProfileDirtyTracker.MarkRequest(s, "/client/game/profile/items/moving");
        Assert.False(ProfileDirtyTracker.MaySkipSave(s));

        ProfileDirtyTracker.OnRealSaveStarting(s);
        Assert.True(ProfileDirtyTracker.MaySkipSave(s));
    }

    [Theory]
    [InlineData("/client/game/keepalive")]
    [InlineData("/launcher/ping")]
    [InlineData("/launcher/server/version")]
    [InlineData("/fika/update/ping")]
    [InlineData("/client/notifier/channel/create")]
    [InlineData("/notifierServer/getwebsocket/abc")]
    [InlineData("/client/putMetrics")]
    [InlineData("/singleplayer/settings/raid/menu")]
    [InlineData("/files/launcher/bg.png")]
    [InlineData("/client/items")]
    [InlineData("/client/globals")]
    public void Pure_paths_do_not_dirty(string purePath)
    {
        var s = NewSession();
        ProfileDirtyTracker.OnRealSaveStarting(s);

        ProfileDirtyTracker.MarkRequest(s, purePath);
        Assert.True(ProfileDirtyTracker.MaySkipSave(s));
    }

    [Theory]
    [InlineData("/client/game/profile/items/moving")]
    [InlineData("/client/match/local/end")]
    [InlineData("/client/quest/list")]
    [InlineData("/client/ragfair/find")]
    [InlineData("/some/unknown/modded/route")]
    public void Unknown_and_mutating_paths_dirty(string path)
    {
        var s = NewSession();
        ProfileDirtyTracker.OnRealSaveStarting(s);

        ProfileDirtyTracker.MarkRequest(s, path);
        Assert.False(ProfileDirtyTracker.MaySkipSave(s));
    }

    [Fact]
    public void Force_interval_expiry_blocks_skip()
    {
        var s = NewSession();
        ProfileDirtyTracker.ForceSaveIntervalSeconds = 0; // everything is instantly stale
        ProfileDirtyTracker.OnRealSaveStarting(s);
        Assert.False(ProfileDirtyTracker.MaySkipSave(s));
        ProfileDirtyTracker.ForceSaveIntervalSeconds = 60;
    }

    [Fact]
    public void Disabled_never_skips_and_never_marks()
    {
        var s = NewSession();
        ProfileDirtyTracker.OnRealSaveStarting(s);
        ProfileDirtyTracker.IsEnabled = false;
        Assert.False(ProfileDirtyTracker.MaySkipSave(s));
        ProfileDirtyTracker.IsEnabled = true;
    }

    // --- FIKA 2.4.6 cross-player writes -------------------------------------------------

    [Fact]
    public void GetProfiles_under_mutating_request_dirties_every_returned_profile()
    {
        // FIKA chat: sender's request enumerates all profiles and writes the recipient's mailbox.
        var sender = NewSession();
        var recipient = NewSession();
        ProfileDirtyTracker.OnRealSaveStarting(sender);
        ProfileDirtyTracker.OnRealSaveStarting(recipient);

        ProfileDirtyTracker.InMutatingRequest.Value = true;
        try
        {
            ProfileDirtyTracker.GetProfilesPostfix(new Dictionary<MongoId, SptProfile>
            {
                [sender] = null!,
                [recipient] = null!,
            });
        }
        finally
        {
            ProfileDirtyTracker.InMutatingRequest.Value = false;
        }

        Assert.False(ProfileDirtyTracker.MaySkipSave(recipient));
        Assert.False(ProfileDirtyTracker.MaySkipSave(sender));
    }

    [Fact]
    public void GetProfiles_outside_a_request_does_not_dirty()
    {
        // Vanilla's per-tick DialogueController.Update enumerates every profile from a
        // timer — it must not defeat the skip for everyone.
        var s = NewSession();
        ProfileDirtyTracker.OnRealSaveStarting(s);

        ProfileDirtyTracker.InMutatingRequest.Value = false;
        ProfileDirtyTracker.GetProfilesPostfix(new Dictionary<MongoId, SptProfile> { [s] = null! });

        Assert.True(ProfileDirtyTracker.MaySkipSave(s));
    }

    [Fact]
    public void Mail_delivery_dirties_recipient_even_outside_a_request()
    {
        // FIKA web API (fika/api/senditem) runs outside SPT's HttpRouter and never saves
        // the recipient explicitly.
        var recipient = NewSession();
        ProfileDirtyTracker.OnRealSaveStarting(recipient);

        ProfileDirtyTracker.InMutatingRequest.Value = false;
        ProfileDirtyTracker.SendMailPostfix(new SendMessageDetails { RecipientId = recipient });

        Assert.False(ProfileDirtyTracker.MaySkipSave(recipient));
    }
}
