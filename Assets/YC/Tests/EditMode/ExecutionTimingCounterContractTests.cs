using NUnit.Framework;
using YC.Application.Sessions;

namespace YC.Tests.EditMode
{
    public sealed class ExecutionTimingCounterContractTests
    {
        [Test]
        public void SubmittedWorkReuseAndExistingPhasesRemainIndependentAcrossSnapshots()
        {
            var counters = new ExecutionTimingCounters { Enabled = true };
            counters.AddSample("kernel.reused_submitted_work", 17);
            counters.AddSample("entity.validation.compare", 23);
            counters.AddSample("character.item_world.publish", 29);
            counters.AddSample("isolated.new_detail", 37);
            var first = counters.Snapshot();
            Assert.That(first["kernel.reused_submitted_work.calls"], Is.EqualTo(1));
            Assert.That(first["kernel.reused_submitted_work.ticks"], Is.EqualTo(17));
            Assert.That(first["entity.validation.compare.ticks"], Is.EqualTo(23));
            Assert.That(first["character.item_world.publish.ticks"], Is.EqualTo(29));
            Assert.That(first["isolated.new_detail.ticks"], Is.EqualTo(37));
            counters.AddSample("kernel.reused_submitted_work", 41);
            var next = counters.Snapshot();
            Assert.That(next["kernel.reused_submitted_work.calls"], Is.EqualTo(2));
            Assert.That(next["kernel.reused_submitted_work.ticks"], Is.EqualTo(58));
            Assert.That(next["entity.validation.compare.ticks"], Is.EqualTo(23));
            Assert.That(first["kernel.reused_submitted_work.ticks"], Is.EqualTo(17));
        }
    }
}
