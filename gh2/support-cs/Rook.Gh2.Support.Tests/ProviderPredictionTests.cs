// Tests of ProviderPrediction.Predict. They need no local fixture: the cases are gh2/contracts/prediction-cases.json,
// drawn from step 1a's probe records.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Rook.Gh2.Support;
using Xunit;

namespace Rook.Gh2.Support.Tests
{
    public class ProviderPredictionTests
    {
        static string ContractsFolder()
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir != null && !File.Exists(Path.Combine(dir.FullName, "contracts", "prediction-cases.json"))) dir = dir.Parent;
            Assert.True(dir != null, "gh2/contracts/prediction-cases.json was not found above the test folder");
            return Path.Combine(dir!.FullName, "contracts");
        }

        static StoredPath? Form(JsonElement e)
        {
            if (e.ValueKind == JsonValueKind.Null) return null;
            return new StoredPath(e.GetProperty("folders").EnumerateArray().Select(x => x.GetString()!).ToArray(),
                                  e.GetProperty("file").GetString()!, e.GetProperty("extension").GetString()!);
        }

        static PredictionContext Context(JsonElement e)
        {
            string kind = e.GetProperty("kind").GetString()!;
            return kind == "file" ? PredictionContext.File(e.GetProperty("directory").GetString()!)
                 : kind == "inner-document" ? PredictionContext.InnerDocument
                 : kind == "no-path" ? PredictionContext.NoPath
                 : throw new InvalidOperationException(kind);
        }

        public static IEnumerable<object[]> CaseIds()
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(ContractsFolder(), "prediction-cases.json")));
            return doc.RootElement.GetProperty("cases").EnumerateArray().Select(c => new object[] { c.GetProperty("id").GetString()! }).ToList();
        }

        static (Prediction got, JsonElement c) Run(string id)
        {
            var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(ContractsFolder(), "prediction-cases.json")));
            var c = doc.RootElement.GetProperty("cases").EnumerateArray().Single(x => x.GetProperty("id").GetString() == id);
            var existing = new HashSet<string>(c.GetProperty("existing").EnumerateArray().Select(x => x.GetString()!), StringComparer.OrdinalIgnoreCase);
            var slot = new ListenSlot(Form(c.GetProperty("slot").GetProperty("absolute")), Form(c.GetProperty("slot").GetProperty("relative")));
            return (ProviderPrediction.Predict(slot, Context(c.GetProperty("context")), existing.Contains), c);
        }

        [Theory]
        [MemberData(nameof(CaseIds))]
        public void Case_gives_the_recorded_candidate_and_basis(string id)
        {
            var (got, c) = Run(id);
            var expect = c.GetProperty("expect");
            Assert.Equal(expect.GetProperty("candidate").GetString(), got.Candidate);
            Assert.Equal(expect.GetProperty("basis").GetString(), got.Basis);
            Assert.False(string.IsNullOrEmpty(got.Witness));
        }

        [Theory]
        [MemberData(nameof(CaseIds))]
        public void The_candidate_is_the_file_whose_value_the_consumer_received(string id)
        {
            // The independent observation: GH2's consumer held `received`; `published` says which file published that value.
            var (got, c) = Run(id);
            if (!c.GetProperty("corroborated").GetBoolean()) return;
            var received = c.GetProperty("received");
            if (received.ValueKind == JsonValueKind.Null)
            {
                Assert.Null(got.Candidate);
                Assert.Contains(got.Basis, new[] { "none", "unknown" });
                return;
            }
            var publishers = c.GetProperty("published").EnumerateObject().Where(p => p.Value.GetString() == received.GetString()).Select(p => p.Name).ToList();
            Assert.Single(publishers);
            Assert.Equal(publishers[0], got.Candidate);
        }

        [Fact]
        public void Relative_form_is_joined_to_the_consumer_directory_and_only_candidates_are_asked_about()
        {
            var asked = new List<string>();
            var slot = new ListenSlot(null, new StoredPath(new[] { "..", "shared" }, "p", ".ghz"));
            var got = ProviderPrediction.Predict(slot, PredictionContext.File(@"C:\proj\models"), p => { asked.Add(p); return p == @"C:\proj\shared\p.ghz"; });
            Assert.Equal(@"C:\proj\shared\p.ghz", got.Candidate);
            Assert.Equal("relative", got.Basis);
            Assert.Equal(new[] { @"C:\proj\shared\p.ghz" }, asked);
        }

        [Fact]
        public void An_absolute_form_that_does_not_exist_in_an_inner_or_pathless_document_is_unknown_not_none()
        {
            var slot = new ListenSlot(new StoredPath(new[] { "C:", "w" }, "p", ".ghz"), new StoredPath(new[] { "." }, "p", ".ghz"));
            foreach (var ctx in new[] { PredictionContext.InnerDocument, PredictionContext.NoPath })
            {
                var got = ProviderPrediction.Predict(slot, ctx, _ => false);
                Assert.Null(got.Candidate);
                Assert.Equal("unknown", got.Basis);
            }
        }

        [Fact]
        public void A_slot_with_neither_form_is_none_everywhere()
        {
            foreach (var ctx in new[] { PredictionContext.File(@"C:\w"), PredictionContext.InnerDocument, PredictionContext.NoPath })
            {
                var got = ProviderPrediction.Predict(new ListenSlot(null, null), ctx, _ => true);
                Assert.Null(got.Candidate);
                Assert.Equal("none", got.Basis);
            }
        }
    }
}
