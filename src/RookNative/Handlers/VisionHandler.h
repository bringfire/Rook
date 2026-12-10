// VisionHandler.h
//
// Native HTTP entry points for the /vision/* routes. All handlers
// proxy through a single managed bridge callback (vision_dispatch,
// ABI v14) with a long-form op discriminator in the request body.
// The managed trampoline (NativeGhBridgeRegistrar.HandleVisionDispatch)
// routes by op to the right managed handler:
//
//   - Image ops (generate, enhance_prompt, capture_depth, list/get/
//     approve/delete artifacts, consume_approved) → VisionHandler.cs
//   - Image estimates and jobs -> ImageJobOpHandler.cs
//   - V2 video ops (submit_video_job, get_video_job, cancel_video_job,
//     get_video_job_result, estimate_video_job) → VideoOpHandler.cs
//
// Each managed handler is the validation boundary for its domain.

#pragma once

namespace httplib { struct Request; struct Response; class ContentReader; }

namespace Rook {
namespace Handlers {

// POST /vision/generate — Gemini image generation from input image +
// prompt. Input is a file path (not an artifact ID, not inline base64).
// Returns an artifact ID and a file path to the generated PNG; the
// response never carries the image bytes (bridge 1 MB buffer).
void HandleVisionGenerate(const httplib::Request& req, httplib::Response& res);

// POST /vision/enhance-prompt — Text-only Gemini call that expands a
// short prompt into a structured prompt. Stores the result as an
// artifact (prompt.json blob) and returns the artifact ID + path.
void HandleVisionEnhancePrompt(const httplib::Request& req, httplib::Response& res);

// POST /vision/capture-depth — Depth map via Arctic display mode
// (RhinoCommon view.CaptureToBitmap). Full Tier 3 viewport-state
// restore discipline applies (see ViewportHandler.cs). Stores the
// depth map as an artifact and returns artifact ID + path.
void HandleVisionCaptureDepth(const httplib::Request& req, httplib::Response& res);

// POST /vision/capture-viewport — Tier 3 viewport capture stored as a
// durable captured_viewport artifact and returned as an artifact envelope.
void HandleVisionCaptureViewport(const httplib::Request& req, httplib::Response& res);

// POST /vision/artifacts/import-image-bytes — Register a base64 PNG/JPEG/WEBP
// image or geometric mask into the ArtifactStore and return its envelope.
// Streams request body through ContentReader so payloads > 15 MiB abort
// before buffering.
void HandleVisionImportImageArtifact(
    const httplib::Request& req,
    httplib::Response& res,
    const httplib::ContentReader& content_reader);

// GET /vision/artifacts — List artifacts with optional filters.
// Query params (?kind=..., ?approved=..., ?limit=N) are folded into
// the forwarded JSON body before dispatch. Response envelope is
// {artifacts: [...], count: N}. Ordering is newest-CreatedAt-first
// with a deterministic Id-ascending tie-break.
void HandleVisionListArtifacts(const httplib::Request& req, httplib::Response& res);

// GET /vision/artifacts/{id} — Fetch one artifact by id. Returns path
// + metadata only; no inline blob bytes (callers read the file at
// file_path directly). 404-equivalent surfaces as success=false with
// an "Artifact '…' not found" data message.
void HandleVisionGetArtifact(const httplib::Request& req, httplib::Response& res);

// POST /vision/artifacts/{id}/approve — Set flags.approved = true on
// an existing artifact. Idempotent. Returns the updated envelope.
void HandleVisionApproveArtifact(const httplib::Request& req, httplib::Response& res);

// DELETE /vision/artifacts/{id} — Hard-delete the artifact (directory
// + blobs + manifest). Returns {artifact_id, deleted: true} on
// success. Orphaned parent_ids on other artifacts are tolerated —
// lineage is history, not referential integrity.
void HandleVisionDeleteArtifact(const httplib::Request& req, httplib::Response& res);

// POST /vision/artifacts/consume-approved — Most recent approved
// artifact filtered by kind (default "generated_image") and optional
// "since" ISO 8601 timestamp. Global scope in v1 — no session or
// document filtering (the manifest schema doesn't carry them).
// Returns {artifact: {...} | null}.
void HandleVisionConsumeApproved(const httplib::Request& req, httplib::Response& res);

// POST /vision/artifacts/import-image — Import a local image file
// (PNG/JPEG/WebP/GIF, <= 30 MiB) into the Vision artifact store under
// kind "imported_image" and blob role "image". Returns the artifact
// envelope with artifact_id and stored file_path.
void HandleVisionImportImage(const httplib::Request& req, httplib::Response& res);

// POST /vision/director/publish-video — Thin proxy to managed
// publish_director_video. Native owns transport only; Python owns
// Director publish validation and managed owns artifact safety.
void HandleVisionDirectorPublishVideo(const httplib::Request& req, httplib::Response& res);

// Configured image discovery, estimates and asynchronous job lifecycle.
// Uses the existing vision_dispatch callback; managed owns validation.
void HandleVisionImageModelsList(const httplib::Request& req, httplib::Response& res);
void HandleVisionImageEstimate(const httplib::Request& req, httplib::Response& res);
void HandleVisionImageSubmit(const httplib::Request& req, httplib::Response& res);
void HandleVisionImageStatus(const httplib::Request& req, httplib::Response& res);
void HandleVisionImageResult(const httplib::Request& req, httplib::Response& res);
void HandleVisionImageCancel(const httplib::Request& req, httplib::Response& res);
void HandleVisionImageJobsList(const httplib::Request& req, httplib::Response& res);

// ─── V2 video routes ────────────────────────────────────────────────
// All five proxy through the same vision_dispatch bridge callback
// (ABI v14, no bump). Long-form op names are injected by native and
// matched by C# canonically; the per-route op string is the wire
// contract that v3.1 D5 pinned. See rook_docs/2026-04-22-v3-video-decisions.md.

// POST /vision/video/jobs — Submit a video generation job. Body
// references input media by artifact_id (D2.1: no inline base64,
// no path refs in V2). Returns {job_id, state} on success;
// returns the typed VideoJobError envelope with HTTP status mapped
// from VideoErrorCode (400/415/500/503) on failure.
void HandleVisionVideoSubmit(const httplib::Request& req, httplib::Response& res);

// GET /vision/video/jobs/{job_id} — Read job status. Returns
// {job_id, state, progress?, result_artifact_id?, error?}.
void HandleVisionVideoStatus(const httplib::Request& req, httplib::Response& res);

// POST /vision/video/jobs/{job_id}/cancel — Request cancellation.
// Returns {job_id, state} where state reflects the post-cancel
// terminal state (typically Cancelled; may be Complete if the job
// finished between the user's intent and the cancel reaching the
// provider).
void HandleVisionVideoCancel(const httplib::Request& req, httplib::Response& res);

// GET /vision/video/jobs/{job_id}/result — Read terminal result.
// Returns {job_id, state, result_artifact_id, files[]}. Fails when
// the job is not Complete or the result artifact is missing.
void HandleVisionVideoResult(const httplib::Request& req, httplib::Response& res);

// POST /vision/video/estimate — First-class cost estimation (v3.1 D3).
// Same body shape as submit; pricing-relevant fields only (model,
// duration, resolution, options, number_of_videos). Returns
// {dollars_usd, model, resolution, duration_seconds, breakdown[],
// pricing}. Both the tab UI's gating modal and a future GH dry-run
// sink consume this route.
void HandleVisionVideoEstimate(const httplib::Request& req, httplib::Response& res);

// ─── V4 video list routes ───────────────────────────────────────────
// V3 shipped these as bridge-only ops on VideoOpHandler. V4 promotes
// both to native HTTP per the parity rule. Both forward through the
// existing vision_dispatch callback (ABI v14 unchanged).

// GET /vision/video/jobs — List recent video jobs from the durable
// ledger. Optional ?limit=N query param. Limit validation lives at
// the managed boundary (VideoOpHandler.TryGetOptionalPositiveInt) —
// this handler folds canonical integer strings into JSON Numbers
// and forwards anything else as raw JSON Strings so managed rejects
// with a typed `field:"limit"` envelope. Returns
// {jobs: [...], warnings: [...], applied_limit}.
void HandleVisionVideoJobsList(const httplib::Request& req, httplib::Response& res);

// GET /vision/video/models — List all video models registered with
// the runtime. No params. Returns {models: [...]} where each entry
// describes model_id, provider, pricing, and capability matrix.
void HandleVisionVideoModelsList(const httplib::Request& req, httplib::Response& res);

// POST /vision/presentation — WebView panel presentation diagnostics
// and operator-forced repair (reconciler spec 2026-06-10). STRICT
// contract {"action":"dump"|"repair"}: native parses the action and
// constructs the managed op body ITSELF ({"op":"get_presentation_
// diagnostics"} or {"op":"repair_presentation"}); any other action is
// rejected with HTTP 400. No user-controlled bytes pass through to
// vision_dispatch. Repair is accepted-and-scheduled — it returns
// scheduled:<n> immediately; outcomes are read via a follow-up dump.
void HandleVisionPresentation(const httplib::Request& req, httplib::Response& res);

} // namespace Handlers
} // namespace Rook
