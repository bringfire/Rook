using System;
using Rook.Gh2.Support;
using Xunit;

namespace Rook.Gh2.Support.Tests
{
    public class AdmissionBudgetTests
    {
        [Fact]
        public void Enforces_file_byte_and_work_limits_without_mutating_state_on_refusal()
        {
            var budget = new AdmissionBudget(maxFiles: 2, maxBytes: 100, maxWork: 50);

            var first = budget.TryAdmit(@"C:\trusted\a.ghz", fileBytes: 60, work: 20);
            Assert.Equal(new AdmissionDecision(true, false, "admitted", 1, 60, 20), first);

            var byteRefused = budget.TryAdmit(@"C:\trusted\too_big.ghz", fileBytes: 41, work: 5);
            Assert.Equal(new AdmissionDecision(false, false, "byte-limit-exceeded", 1, 60, 20), byteRefused);

            var workRefused = budget.TryAdmit(@"C:\trusted\too_busy.ghz", fileBytes: 10, work: 31);
            Assert.Equal(new AdmissionDecision(false, false, "work-limit-exceeded", 1, 60, 20), workRefused);

            var overflowByteRefused = budget.TryAdmit(@"C:\trusted\huge.ghz", fileBytes: long.MaxValue, work: 0);
            Assert.Equal(new AdmissionDecision(false, false, "byte-limit-exceeded", 1, 60, 20), overflowByteRefused);

            var second = budget.TryAdmit(@"C:\trusted\b.ghz", fileBytes: 40, work: 30);
            Assert.Equal(new AdmissionDecision(true, false, "admitted", 2, 100, 50), second);

            var fileRefused = budget.TryAdmit(@"C:\trusted\c.ghz", fileBytes: 0, work: 0);
            Assert.Equal(new AdmissionDecision(false, false, "file-limit-exceeded", 2, 100, 50), fileRefused);
        }

        [Fact]
        public void Cycle_stopping_treats_already_visited_as_zero_cost()
        {
            var budget = new AdmissionBudget(maxFiles: 10, maxBytes: 100, maxWork: 100);
            Assert.Equal("admitted", budget.TryAdmit(@"C:\Trusted\Sub\File.ghz", 10, 10).Reason);

            var again = budget.TryAdmit("c:/Trusted/Sub/File.ghz", 999, 999);
            Assert.Equal(new AdmissionDecision(true, true, "already-visited", 1, 10, 10), again);

            var distinct = budget.TryAdmit(@"C:\Trusted\Sub\file.ghz", 5, 5);
            Assert.Equal(new AdmissionDecision(true, false, "admitted", 2, 15, 15), distinct);
        }

        [Fact]
        public void Rejects_negative_limits_or_inputs()
        {
            Assert.Throws<ArgumentOutOfRangeException>(() => new AdmissionBudget(-1, 10, 10));
            Assert.Throws<ArgumentOutOfRangeException>(() => new AdmissionBudget(1, -1, 10));
            Assert.Throws<ArgumentOutOfRangeException>(() => new AdmissionBudget(1, 10, -1));
            var budget = new AdmissionBudget(1, 10, 10);
            Assert.Throws<ArgumentOutOfRangeException>(() => budget.TryAdmit(@"C:\a.ghz", fileBytes: -1));
            Assert.Throws<ArgumentOutOfRangeException>(() => budget.TryAdmit(@"C:\a.ghz", work: -1));
            Assert.Throws<ArgumentException>(() => budget.TryAdmit("   "));
        }

        [Fact]
        public void CheckTransitive_summarizes_sequence_and_stops_at_first_exceeding_entry()
        {
            var ok = AdmissionBudget.CheckTransitive(new[]
            {
                new TransitiveBudgetEntry(@"C:\a.ghz", 5, 2),
                new TransitiveBudgetEntry("c:/a.ghz", 5, 2),
                new TransitiveBudgetEntry(@"C:\b.ghz", 5, 3),
            }, maxFiles: 2, maxBytes: 10, maxWork: 5);
            Assert.True(ok.Admitted);
            Assert.Equal(2, ok.Files);
            Assert.Equal(10, ok.Bytes);
            Assert.Equal(5, ok.Work);

            var stopped = AdmissionBudget.CheckTransitive(new[]
            {
                new TransitiveBudgetEntry(@"C:\a.ghz", 5, 2),
                new TransitiveBudgetEntry(@"C:\b.ghz", 6, 1),
            }, maxFiles: 3, maxBytes: 10, maxWork: 10);
            Assert.False(stopped.Admitted);
            Assert.Equal("byte-limit-exceeded", stopped.Reason);
            Assert.Equal(@"C:\b.ghz", stopped.StoppedAt);
        }
    }
}
