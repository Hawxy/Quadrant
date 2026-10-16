namespace Quadrant.Interop.Tests;

public class SessionProcessTests
{
    [Test]
    public async Task Finds_the_session_of_the_current_process()
    {
        var session = SessionProcess.SessionOf(Environment.ProcessId);

        await Assert.That(session).IsNotNull();
    }

    [Test]
    public async Task Reports_no_session_for_a_process_that_does_not_exist()
    {
        // Process ids are multiples of four, so this one never exists.
        await Assert.That(SessionProcess.SessionOf(int.MaxValue - 2)).IsNull();
    }
}
