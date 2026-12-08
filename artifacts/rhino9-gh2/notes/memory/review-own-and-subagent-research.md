---
name: review-own-and-subagent-research
description: "Aaron's correction 2026-11-22: research and sub-agent reports must be reviewed and verified before they shape a proposal — wrong research makes wrong assumptions; Astra review is for blind spots, not a substitute"
metadata:
  node_type: memory
  type: feedback
  originSessionId: 0483478b-487d-43c0-a090-a714827906ec
  modified: 2026-11-22T13:20:40.458Z
---

On 2026-11-22, after Astra's review of the Rhino 9 / Grasshopper 2 campaign start ([[rhino9-gh2-campaign]]) found overstated claims, a mis-attributing call graph and unsafe rollback scripts, Aaron said: "some of these mistakes are because you did not review your work or perhaps your sub-agent's work. We cannot have that. Your mental model, like everyone else's, is formed from the research, so if your research is wrong, your assumptions will be wrong. Please dive deep and fix your errors and then re-review with Astra...Astra is here to help you see your blindspots and that is natural."

What had gone wrong (specifics): I read one of six sub-agent reports in full and only summaries of the rest, then wrote a proposal from them; qualifications the reports kept ("inferred from IL", "unverified at runtime") were dropped in my summary; live results were kept only in the transcript, not on disk; a tool I built (the API graph) was never tested against a case with a known answer; throwaway scripts were left with destructive rollback paths.

**Why:** the research is what the mental model is built from, for me and for him. An unreviewed report becomes an assumption, and assumptions drive design decisions.

**How to apply:**
- Before writing a synthesis from sub-agent reports, read every report in full and check its load-bearing claims myself against a source the report did not use (the installed binary or its docs, a live probe, a file on disk). Say which claims I checked and which I did not.
- Carry each claim's evidence class into the synthesis unchanged: observed live / documented / inferred / unverified. Never promote one observation to a rule.
- Keep live evidence replayable: the probe script and its output saved to disk, tied to the build and process it ran in.
- Test any tool I build against a fixture whose expected answer was written independently of the tool.
- Review my own work before presenting it; then use Astra for blind spots ([[astra-review-root-cause-first]]). My interpretation: Astra's review is expected and welcome, but it is the second check, not the first.

**What the second Astra round added (2026-11-22; Astra's finding, my wording):** having evidence on disk was not enough — several of my checks could not tell the right answer from a plausible wrong one. An unchanged event count hid a "start with nothing to compute"; a test that both overload targets appear passed with the two call sites swapped; a matching hash proved a file's identity but not who owned it; a "negative" was read before the thing it was supposed to exclude had happened.
- For each claim a design rests on, write down one plausible wrong explanation and make the observation separate the two; if it cannot, mark the claim as not separated.
- Show a test can fail: break the thing it tests (a mutant of the tool or script) and require the test to report it. A first run that is all green proves little.
- A claim written without its own test ("whatever the signature says") is untested even if it turns out true.

**What the third round added (same day; Astra's finding, my wording):** a check can confirm the right *value* while losing the *identity* of the thing that produced it. My recovery code validated one journal row and then acted on a path from another; a fixture check identified "the expected overload" by the very body it was checking; a value seen after a solve was credited to an earlier file read.
- Derive every path or id an action uses from first principles and compare the record against it; never validate A and then act on B.
- An expected answer in a test must be anchored outside the thing under test (a declaration order, a second reader, a marker file written by the disputed code itself).
- State a measurement as what was seen ("no start event within 2 s"), not as the conclusion it suggests ("no start requested").
- Fixing review findings creates new unreviewed code. After a rewrite, read it again as an adversary before calling it fixed, and say plainly in the report what has not been re-reviewed.
