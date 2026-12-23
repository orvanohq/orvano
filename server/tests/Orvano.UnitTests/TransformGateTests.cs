using Microsoft.Extensions.Options;
using Orvano.Modules.Storage;
using Orvano.Modules.Storage.Transforms;
using Orvano.Wire.Ids;

namespace Orvano.UnitTests;

/// <summary>How projects share the image transform gate (spec 0101, AC-6).</summary>
public sealed class TransformGateTests
{
    private static readonly ProjectId Busy = ProjectId.New();
    private static readonly ProjectId Other = ProjectId.New();
    private static readonly ProjectId Third = ProjectId.New();

    // How long a test waits for an answer that is due at once, so a gate that never answers fails it.
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(5);

    private readonly List<Job> _jobs = [];

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_free_slot_goes_to_the_waiting_project_that_holds_the_fewest_in_turn()
    {
        var gate = Gate(2);
        var busy = Enumerable.Range(0, 6).Select(i => Add(gate, Busy, $"busy{i}")).ToList();
        Assert.Equal(["busy0", "busy1"], Running());

        // The busy project has four waiting and the others came last. While it still holds a slot they go first; then it
        // takes its own turn, and the third project follows before anyone gets a second slot.
        Add(gate, Other, "other0");
        Add(gate, Other, "other1");
        Add(gate, Third, "third0");
        await EndAsync(busy[0]);
        Assert.Equal(["busy1", "other0"], Running());
        await EndAsync(busy[1]);
        Assert.Equal(["busy2", "other0"], Running());
        await EndAsync(busy[2]);
        Assert.Equal(["other0", "third0"], Running());
        await EndAsync(Find("other0"));
        Assert.Equal(["other1", "third0"], Running());
    }

    [Fact]
    public async Task One_project_fills_at_most_half_the_waiting_places()
    {
        var gate = Gate(2);
        _ = Enumerable.Range(0, 6).Select(i => Add(gate, Busy, $"busy{i}")).ToList();
        await Assert.ThrowsAsync<TransformBusyException>(() => Add(gate, Busy, "busy6").Work.Done.Task.WaitAsync(Patience, Cancel));

        // The other half is there for everyone else, up to 4 x MaxConcurrent in all.
        var others = Enumerable.Range(0, 4).Select(i => Add(gate, i < 2 ? Other : Third, $"others{i}")).ToList();
        Assert.All(others, job => Assert.False(job.Work.Done.Task.IsCompleted));
        await Assert.ThrowsAsync<TransformBusyException>(() => Add(gate, ProjectId.New(), "late").Work.Done.Task.WaitAsync(Patience, Cancel));
    }

    [Fact]
    public async Task Guests_leave_one_slot_and_a_waiting_guest_never_blocks_a_caller_with_a_credential()
    {
        var gate = Gate(2);
        var guest = Add(gate, Busy, "guest0", credentialed: false);
        Add(gate, Busy, "guest1", credentialed: false);
        Assert.Equal(["guest0"], Running());
        Add(gate, Busy, "key", credentialed: true);
        Assert.Equal(["guest0", "key"], Running());
        await EndAsync(guest);
        Assert.Equal(["guest1", "key"], Running());

        var single = Gate(1);
        Add(single, Other, "alone", credentialed: false);
        Assert.Contains("alone", Running());
    }

    [Fact]
    public async Task A_caller_that_leaves_or_times_out_gives_its_place_back()
    {
        var time = new Clock();
        var gate = Gate(1, time);
        var first = Add(gate, Busy, "first");
        var left = Add(gate, Busy, "left");
        TransformGate.Leave(left.Work);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => left.Work.Done.Task.WaitAsync(Patience, Cancel));
        var slow = Add(gate, Busy, "slow");
        time.FireAll();
        await Assert.ThrowsAsync<TransformBusyException>(() => slow.Work.Done.Task.WaitAsync(Patience, Cancel));

        var next = Add(gate, Busy, "next");
        await EndAsync(first);
        Assert.Equal(["next"], Running());
        Assert.False(next.Work.Done.Task.IsCompleted);
    }

    private static TransformGate Gate(int slots, TimeProvider? time = null)
    {
        var options = new StorageOptions();
        options.Transforms.MaxConcurrent = slots;
        options.Transforms.QueueTimeout = TimeSpan.FromMinutes(5);
        return new TransformGate(Options.Create(options), time ?? TimeProvider.System);
    }

    private Job Add(TransformGate gate, ProjectId project, string name, bool credentialed = true)
    {
        var job = new Job(name);
        _jobs.Add(job);
        job.Work = gate.Join("/" + name, project, credentialed, () =>
        {
            job.Started = true;
            return job.End.Task;
        });
        return job;
    }

    private Job Find(string name) => _jobs.Single(j => j.Name == name);

    // The next work starts on its own continuation, so this waits until nothing more starts.
    private async Task EndAsync(Job job)
    {
        var started = _jobs.Count(j => j.Started);
        job.End.SetResult(new TransformResult("/nothing", false));
        await job.Work.Done.Task;
        for (var i = 0; i < 500 && _jobs.Count(j => j.Started) == started; i++)
        {
            await Task.Delay(10, Cancel);
        }
    }

    private IEnumerable<string> Running() => _jobs.Where(j => j.Started && !j.End.Task.IsCompleted).Select(j => j.Name).Order(StringComparer.Ordinal);

    private sealed class Job(string name)
    {
        public string Name { get; } = name;

        public TaskCompletionSource<TransformResult> End { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TransformWork Work { get; set; } = null!;

        public volatile bool Started;
    }

    // Timers fire only when the test says so.
    private sealed class Clock : TimeProvider
    {
        private readonly List<(TimerCallback Callback, object? State)> _timers = [];

        public void FireAll()
        {
            foreach (var (callback, state) in _timers.ToList())
            {
                callback(state);
            }
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            _timers.Add((callback, state));
            return new NoTimer();
        }

        private sealed class NoTimer : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => true;

            public void Dispose()
            {
            }

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }
}
