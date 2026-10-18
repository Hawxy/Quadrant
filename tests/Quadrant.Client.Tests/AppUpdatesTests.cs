using Quadrant.Client.Updates;

namespace Quadrant.Client.Tests;

public class AppUpdatesTests
{
    [Test]
    public async Task A_build_that_is_not_installed_never_asks_the_feed()
    {
        var feed = new FakeFeed { IsInstalled = false, Latest = "2.0.0" };
        var updates = new AppUpdates(feed);

        await updates.CheckAsync();
        await updates.RunAsync();

        await Assert.That(updates.Status.State).IsEqualTo(UpdateState.Unavailable);
        await Assert.That(feed.Checks).IsEqualTo(0);
    }

    [Test]
    public async Task A_newer_release_is_offered_and_none_means_up_to_date()
    {
        var feed = new FakeFeed();
        var updates = new AppUpdates(feed);

        await updates.CheckAsync();
        await Assert.That(updates.Status.State).IsEqualTo(UpdateState.UpToDate);
        await Assert.That(updates.ShouldOffer).IsFalse();

        feed.Latest = "1.2.0";
        await updates.CheckAsync();
        await Assert.That(updates.Status).IsEqualTo(new UpdateStatus(UpdateState.Available, "1.2.0"));
        await Assert.That(updates.ShouldOffer).IsTrue();
    }

    [Test]
    public async Task A_failed_check_reports_why_but_keeps_a_release_already_found()
    {
        var feed = new FakeFeed { CheckError = new HttpRequestException("offline") };
        var updates = new AppUpdates(feed);

        await updates.CheckAsync();
        await Assert.That(updates.Status).IsEqualTo(new UpdateStatus(UpdateState.Failed, Error: "offline"));

        feed.CheckError = null;
        feed.Latest = "1.2.0";
        await updates.CheckAsync();
        feed.CheckError = new HttpRequestException("offline");
        await updates.CheckAsync();
        await Assert.That(updates.Status).IsEqualTo(new UpdateStatus(UpdateState.Available, "1.2.0"));
    }

    [Test]
    public async Task A_cancelled_check_puts_the_state_back()
    {
        var feed = new FakeFeed { Latest = "1.2.0" };
        var updates = new AppUpdates(feed);
        using var cancel = new CancellationTokenSource();
        await cancel.CancelAsync();

        await Assert.That(async () => { await updates.CheckAsync(cancel.Token); }).Throws<OperationCanceledException>();
        await Assert.That(updates.Status.State).IsEqualTo(UpdateState.UpToDate);
    }

    [Test]
    public async Task A_dismissed_release_is_not_offered_again_but_a_newer_one_is()
    {
        var feed = new FakeFeed { Latest = "1.2.0" };
        var updates = new AppUpdates(feed);
        await updates.CheckAsync();

        updates.Dismiss();
        await updates.CheckAsync();
        await Assert.That(updates.ShouldOffer).IsFalse();

        feed.Latest = "1.3.0";
        await updates.CheckAsync();
        await Assert.That(updates.ShouldOffer).IsTrue();
    }

    [Test]
    public async Task A_download_reports_each_new_clamped_percent_and_ends_ready()
    {
        var feed = new FakeFeed { Latest = "1.2.0", Progress = [0, 40, 140] };
        var updates = new AppUpdates(feed);
        var seen = new List<UpdateStatus>();
        await updates.CheckAsync();
        updates.Changed += seen.Add;

        await Assert.That(await updates.DownloadAsync()).IsTrue();

        UpdateStatus[] expected =
        [
            new(UpdateState.Downloading, "1.2.0"),
            new(UpdateState.Downloading, "1.2.0", 40),
            new(UpdateState.Downloading, "1.2.0", 100),
            new(UpdateState.Ready, "1.2.0", 100),
        ];
        await Assert.That(seen.SequenceEqual(expected)).IsTrue();
        await Assert.That(updates.ShouldOffer).IsTrue();
    }

    [Test]
    public async Task A_failed_download_leaves_the_release_available_to_try_again()
    {
        var feed = new FakeFeed { Latest = "1.2.0", DownloadError = new IOException("disk full") };
        var updates = new AppUpdates(feed);
        await updates.CheckAsync();

        await Assert.That(await updates.DownloadAsync()).IsFalse();
        await Assert.That(updates.Status).IsEqualTo(new UpdateStatus(UpdateState.Available, "1.2.0", Error: "disk full"));

        feed.DownloadError = null;
        await Assert.That(await updates.DownloadAsync()).IsTrue();
        await Assert.That(updates.Status.State).IsEqualTo(UpdateState.Ready);
    }

    [Test]
    public async Task No_check_runs_while_downloading_or_once_downloaded()
    {
        var feed = new FakeFeed { Latest = "1.2.0", DownloadGate = new TaskCompletionSource() };
        var updates = new AppUpdates(feed);
        await updates.CheckAsync();

        var download = updates.DownloadAsync();
        await updates.CheckAsync();
        await Assert.That(updates.Status.State).IsEqualTo(UpdateState.Downloading);

        feed.DownloadGate.SetResult();
        await download;
        feed.Latest = "1.3.0";
        await updates.CheckAsync();
        await Assert.That(updates.Status).IsEqualTo(new UpdateStatus(UpdateState.Ready, "1.2.0", 100));
        await Assert.That(feed.Checks).IsEqualTo(1);
    }

    [Test]
    public async Task Restarting_needs_a_download_and_asks_for_the_service_update_only_when_told()
    {
        var feed = new FakeFeed { Latest = "1.2.0" };
        var updates = new AppUpdates(feed);
        await updates.CheckAsync();

        await Assert.That(() => updates.Restart(updateService: false)).Throws<InvalidOperationException>();

        await updates.DownloadAsync();
        updates.Restart(updateService: false);
        updates.Restart(updateService: true);

        await Assert.That(feed.Restarts[0]).IsEmpty();
        await Assert.That(feed.Restarts[1].SequenceEqual([AppUpdates.UpdateServiceArgument])).IsTrue();
    }

    [Test]
    public async Task The_current_version_leaves_out_build_metadata()
    {
        var version = AppUpdates.CurrentVersion(typeof(AppUpdates).Assembly);

        await Assert.That(version).DoesNotContain('+');
        await Assert.That(Version.TryParse(version.Split('-')[0], out _)).IsTrue();
    }

    private sealed class FakeFeed : IUpdateFeed
    {
        public bool IsInstalled { get; set; } = true;

        public string? Latest { get; set; }

        public Exception? CheckError { get; set; }

        public Exception? DownloadError { get; set; }

        public int[] Progress { get; set; } = [];

        public TaskCompletionSource? DownloadGate { get; set; }

        public int Checks { get; private set; }

        public List<IReadOnlyList<string>> Restarts { get; } = [];

        public Task<string?> CheckAsync(CancellationToken cancellation)
        {
            cancellation.ThrowIfCancellationRequested();
            Checks++;
            return CheckError is null ? Task.FromResult(Latest) : Task.FromException<string?>(CheckError);
        }

        public async Task DownloadAsync(Action<int> progress, CancellationToken cancellation)
        {
            if (DownloadGate is not null)
                await DownloadGate.Task;

            if (DownloadError is not null)
                throw DownloadError;

            foreach (var percent in Progress)
                progress(percent);
        }

        public void ApplyAndRestart(IReadOnlyList<string> restartArgs) => Restarts.Add(restartArgs);
    }
}
