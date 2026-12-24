// Rook Vision — Pattern A WebUI
//
// All network-style calls leave this file through `bridgeCall()`, which
// goes through `window.rookBridge.invoke("vision", {op, ...})`. There
// are no `fetch()` calls, no XHR, no localhost — the CSP enforces
// `connect-src 'none'`. The Vision WebSurface routes each op to the
// correct VisionHandler dispatcher (async / UI-thread / off-UI).
//
// Lifted and trimmed from SA_Banana's WebUI (image track only). Video
// functionality — Veo client, job manager, interpolation modes, cost
// confirmation, NLE handoffs — is intentionally absent. See PR-7b for
// the lift scope.

// ─── Bridge ───────────────────────────────────────────────────────

/**
 * Invoke a Vision op over the JS↔C# bridge. Returns the dispatcher's
 * response data on success (`success: true`) or throws with the
 * failure message on `success: false`. Every call site should
 * `try/catch` and surface the error via the local status area.
 */
async function bridgeCall(op, args) {
    if (!window.rookBridge || !window.rookBridge.invoke) {
        throw new Error("Bridge unavailable — is this running inside Rook?");
    }
    const payload = Object.assign({ op }, args || {});
    const response = await window.rookBridge.invoke("vision", payload);
    if (!response || typeof response !== "object") {
        throw new Error("Vision response was not an object.");
    }
    if (response.success === true) {
        return response.data;
    }
    // PR-V3: surface structured errors from VideoOpHandler.FailWithError —
    // the response data carries {code, message, retryable, field} so the
    // UI can show typed, field-specific feedback. The thrown error keeps
    // backward compatibility (string-y `.message` still works for callers
    // that only display it) but adds .code/.field/.retryable so video
    // forms can highlight the offending input.
    const data = response.data;
    let err;
    if (typeof data === "string") {
        err = new Error(data);
    } else if (data && typeof data === "object" && typeof data.message === "string") {
        err = new Error(data.message);
        err.code = data.code;
        err.field = data.field;
        err.retryable = data.retryable;
        copyImageExecutionFields(err, data);
        copyVideoExecutionFields(err, data);
    } else {
        err = new Error("Vision op failed.");
    }
    throw err;
}

async function reconstructionBridgeCall(op, args) {
    if (!window.rookBridge || !window.rookBridge.invoke) {
        throw new Error("Bridge unavailable — is this running inside Rook?");
    }
    const response = await window.rookBridge.invoke(
        "reconstruction",
        Object.assign({ op }, args || {}));
    if (response && response.success === true) return response.data;
    const data = response && response.data;
    let err;
    if (typeof data === "string") {
        err = new Error(data);
    } else if (data && typeof data === "object" && typeof data.message === "string") {
        err = new Error(data.message);
        err.code = data.code;
        err.field = data.field;
        err.retryable = data.retryable;
        if (data.details && typeof data.details === "object") {
            err.details = data.details;
        }
    } else {
        err = new Error("Reconstruction op failed.");
    }
    throw err;
}

// Helper for status strips: render a structured error's user-facing
// text. Includes the offending field where present so the user can
// see "options.person_generation: ..." rather than just the message.
function errorToText(e) {
    if (!e) return "Vision op failed.";
    if (e.field) return `${e.field}: ${e.message}`;
    return e.message || "Vision op failed.";
}

// Configured forms use the same unconfirmed request for estimates and submission.
// No legacy UI values or client-side pricing calculations enter this builder.
function buildConfiguredModelRequest(state) {
    const descriptor = state.descriptor;
    const request = {model: descriptor.model_id, operation: descriptor.operation_id, ...state.common.readOptions(), options: state.options.readOptions()};
    const media = state.readMedia();
    if (media.length) request.media = media;
    return request;
}
function showCatalogDiagnostics(modality, diagnostics) {
    const ids = modality === "image" ? ["image-catalog-diagnostics", "studio-catalog-diagnostics"] : ["video-catalog-diagnostics"];
    const text = (diagnostics || []).map(d => `${d.file} ${d.pointer}: ${d.message}`).join("\n");
    for (const id of ids) { const target = document.getElementById(id); if (target) target.textContent = text; }
}
function toggleConfiguredLegacy(ids, configured) {
    for (const id of ids) {
        const node = document.getElementById(id);
        const row = node?.closest?.('.option-group, .prompt-input-container, .reference-section, .video-frames-section') || node;
        row?.classList.toggle('configured-legacy-hidden', configured);
    }
}
function syncConfiguredImageForms() {
    for (const surface of ['generate','studio']) {
        const studio = surface === 'studio', prefix = studio ? 'studio-' : '';
        const model = selectedImageModel(studio ? el.studioModelSelect : el.modelSelect);
        const operations = configuredOperations(model);
        const edit = !studio && operations.find(d => d.operation_id === 'image_to_image');
        const descriptors = edit ? [edit] : operations, signature = JSON.stringify(descriptors);
        const old = configuredImageForms[surface], container = document.getElementById(`${surface}-configured-controls`);
        if (!container) continue;
        if (old?.hasActiveJob?.()) continue;
        if (old?.signature !== signature) {
            old?.dispose(); delete configuredImageForms[surface];
            if (descriptors.length) {
                const form = createConfiguredModelForm(container, {...model, operations:descriptors}, () => {}, !!edit);
                form.signature = signature; configuredImageForms[surface] = form;
            }
        }
        container.classList.toggle('hidden', !descriptors.length);
        // The paid-tier note describes the built-in models only.
        if (!studio) document.getElementById('model-paid-hint')?.classList.toggle('configured-legacy-hidden', !!descriptors.length);
        toggleConfiguredLegacy([`${prefix}prompt`,`${prefix}resolution-select`,`${prefix}aspect-select`,`${prefix}add-reference-btn`], !!descriptors.length);
    }
}
async function generateConfiguredImage(form, studio) {
    const btn = studio ? el.studioGenerateBtn : el.generateBtn;
    const text = studio ? el.studioGenerateText : el.generateText;
    const spinner = studio ? el.studioGenerateSpinner : el.generateSpinner;
    const show = studio ? showStudioStatus : showStatus;
    let resolveDetach;
    const detachPromise = new Promise(r => { resolveDetach = r; });
    const detachControl = { detached: false, promise: detachPromise, detach() { if (!this.detached) { this.detached = true; resolveDetach(); } } };
    const modelSelect = studio ? el.studioModelSelect : el.modelSelect;
    if (modelSelect) modelSelect.disabled = true;
    setGenerating(btn,text,spinner,true);
    try {
        const quote = await form.estimate('image_estimate');
        if (!quote) return;
        const isVariable = quote.pricing_basis === 'variable_estimate' || quote.pricing?.pricing_basis === 'variable_estimate';
        const confirmPrompt = isVariable
            ? `${configuredPriceLabel(quote)}\nThis model is token-billed by fal; final charges may exceed this confirmation amount. Generate anyway?`
            : `${configuredPriceLabel(quote)}\nConfirm this maximum estimated cost and generate?`;
        if (!window.confirm(confirmPrompt)) return;
        const args = form.confirmedRequest();
        // Confirmation is single-use; another click requires a fresh estimate.
        form.invalidate();
        const result = await awaitImageJobResult(
            args,
            studio ? showStudioImageJobStatus : showImageJobStatus,
            id => form.setJob(id, () => detachControl.detach()),
            detachControl);
        if (result && result.detached) {
            show(`Detached from job ${result.job_id}; job continues in background.`, 'info');
            return;
        }
        if (studio) {
            renderStudioGeneratedArtifact(result.result_artifact_id, result.files, 'generate', 'Image generated.');
        } else renderGeneratedArtifact({artifact_id:result.result_artifact_id, files:result.files},'Image generated.');
    } catch(e) {
        form.setValidation(e.field_errors || [{field:e.field || 'generation',message:e.message}]);
        show([errorToText(e),configuredCancellationNotice(e)].filter(Boolean).join(' · '),'error');
    } finally {
        form.setJob(null);
        if (modelSelect) modelSelect.disabled = false;
        syncConfiguredImageForms();
        setGenerating(btn,text,spinner,false);
    }
}

// Display names for the closed operation and media-role vocabularies of configured models.
const CONFIGURED_OPERATION_NAMES = {text_to_image:'Text to image', image_to_image:'Image to image', text_to_video:'Text to video', image_to_video:'Image to video', first_last_frame_to_video:'First and last frame to video'};
const CONFIGURED_MEDIA_NAMES = {primary_image:'Image', start_frame:'Start image', end_frame:'End image', reference_image:'Reference images'};
function configuredOperations(model) {
    return Array.isArray(model?.operations) ? model.operations.filter(d => d && typeof d === 'object' && d.operation_id && d.submission_contract) : [];
}
function configuredPriceLabel(quote) {
    const p = quote.pricing || {};
    const min = p.estimate_min_usd, max = p.estimate_max_usd;
    const variable = p.pricing_basis === 'variable_estimate' || quote.pricing_basis === 'variable_estimate';
    if (variable) {
        return min === undefined || max === undefined
            ? `Est. USD $${quote.max_estimated_cost_usd} (variable token billing)`
            : `Est. USD $${min}${String(min) === String(max) ? '' : ` – $${max}`} (variable token billing · confirmation $${quote.max_estimated_cost_usd})`;
    }
    return min === undefined || max === undefined ? `Maximum USD $${quote.max_estimated_cost_usd}`
        : `USD $${min}${String(min) === String(max) ? '' : ` – $${max}`} · Maximum $${quote.max_estimated_cost_usd}`;
}
function configuredCancellationNotice(data) {
    const c = data?.cancellation || data?.configured_fal_execution?.cancellation;
    if (!c) return '';
    const labels = {confirmed_cancelled:'Remote cancellation confirmed.', cancellation_requested:'Remote cancellation requested; not confirmed.', already_completed:'Compute completed remotely; local monitoring stopped.', already_terminal:`Remote operation already terminal${c.remote_terminal_state ? ': ' + c.remote_terminal_state : ''}.`, failed:'Remote cancellation failed; compute may continue.', unavailable:'Remote cancellation unavailable; compute may continue.',local_stop_only:'Local monitoring stopped; remote cancellation not confirmed.',not_requested:'Remote cancellation not requested.'};
    return `${c.local_stopped ? 'Local work stopped. ' : ''}${labels[c.remote_disposition] || 'Remote cancellation not confirmed.'}`;
}
const CONFIGURED_MAX_INPUT_BYTES = 30 * 1024 * 1024;
const CONFIGURED_VIDEO_MAX_INPUT_BYTES = 8_000_000;
const CONFIGURED_MAX_AGGREGATE_BYTES = 64 * 1024 * 1024;

function createConfiguredModelForm(container, model, onChange, useViewport = false) {
    let revision = 0, disposed = false, quote = null, controls, common, options, descriptor, mediaSlots = [], mediaRevision = 0;
    const listeners = [], mediaListeners = [], sizeBytesByChoice = new Map();
    const state = {get descriptor(){return descriptor;},get common(){return common;},get options(){return options;},readMedia};
    const named = (text) => { const span = document.createElement('span'); span.className = 'select-label'; span.textContent = text; return span; };
    const operation = document.createElement('select'); operation.dataset.configuredOperation = 'true';
    const title = document.createElement('label'); title.appendChild(named('Operation')); title.appendChild(operation);
    for (const d of configuredOperations(model)) {
        const item = document.createElement('option'); item.value = d.operation_id; item.textContent = CONFIGURED_OPERATION_NAMES[d.operation_id] || window.RookModelControls.displayName(d.operation_id); operation.appendChild(item);
    }
    // A model with one operation has nothing to pick; the control stays in the form for its value.
    title.hidden = configuredOperations(model).length < 2;
    const fields = document.createElement('div'), media = document.createElement('div');
    const errors = document.createElement('div'); errors.className = 'model-field-error'; errors.setAttribute('aria-live','polite');
    const price = document.createElement('div'); price.className = 'configured-price'; price.setAttribute('aria-live','polite');
    const estimateButton = document.createElement('button'); estimateButton.type = 'button'; estimateButton.className = 'btn btn-secondary'; estimateButton.textContent = 'Estimate cost';
    const cancelButton = document.createElement('button'); cancelButton.type = 'button'; cancelButton.className = 'btn btn-secondary'; cancelButton.textContent = 'Stop image job'; cancelButton.hidden = true;
    const detachButton = document.createElement('button'); detachButton.type = 'button'; detachButton.className = 'btn btn-secondary'; detachButton.textContent = 'Detach'; detachButton.hidden = true;
    let jobId = null, detachHandler = null;
    container.replaceChildren(title,fields,media,errors,price,estimateButton,cancelButton,detachButton);
    function listen(node,event,fn,list = listeners){node.addEventListener(event,fn);list.push(()=>node.removeEventListener(event,fn));}
    function identity(){return `${descriptor.model_id}/${descriptor.operation_id}/${descriptor.definition_hash}/${descriptor.revision}`;}
    function invalidate(){revision++;quote=null;price.textContent='Obtain a fresh estimate before generation.';}
    function readMedia(){
        const inputs=mediaSlots.filter(s=>s.input.value).map(s=>({semantic_role:s.role,...JSON.parse(s.input.value)}));
        if(useViewport && capturedViewport?.artifact_id)
            inputs.unshift({semantic_role:'primary_image',artifact_id:capturedViewport.artifact_id,artifact_role:'image'});
        return inputs;
    }
    function validateMediaBudget(){
        let total=0, hasAnySize=false;
        for(const s of mediaSlots){
            if(!s.input.value)continue;
            const sz=sizeBytesByChoice.get(s.input.value);
            if(typeof sz==='number'){hasAnySize=true;total+=sz;}
        }
        if(hasAnySize && total>CONFIGURED_MAX_AGGREGATE_BYTES){
            errors.textContent='media: Selected images exceed the 64 MiB combined configured upload limit.';
            return false;
        }
        return true;
    }
    function context(){controls.updateContext({values:controls.effectiveValues(),media:readMedia()});}
    function changed(){if(disposed)return;invalidate();errors.textContent='';validateMediaBudget();context();onChange();}
    function setValidation(values){const list=Array.isArray(values)?values:[];controls.setValidation(list);errors.textContent=list.map(e=>`${e.field}: ${e.message}`).join(' ');}
    async function refreshMedia(){
        const token=++mediaRevision;
        try {
            const results=await Promise.all(['generated_image','captured_viewport','preprocessed_image','imported_image','generated_video','imported_video'].map(kind=>bridgeCall('list_artifacts',{kind,limit:100})));
            if(disposed || token!==mediaRevision)return;
            const choices=new Map();
            sizeBytesByChoice.clear();
            const isVideoForm = descriptor?.submission_contract === 'video_job';
            const runtimeMaxBytes = isVideoForm ? CONFIGURED_VIDEO_MAX_INPUT_BYTES : CONFIGURED_MAX_INPUT_BYTES;
            const sizeBytesByKey = new Map();
            for(const data of results) for(const artifact of data.artifacts||[]) for(const file of artifact.files||[]) {
                const allowedVideo = ['start_frame','end_frame'].includes(file.role);
                const allowedForVideoFormImage = ['image','input_image','start_frame','end_frame'].includes(file.role) || /^layer_\d+$/.test(file.role);
                const isImageRole = /^layer_\d+$/.test(file.role) || ['image','input_image','viewport','depth_map','preprocessed_image'].includes(file.role);
                if (isVideoForm) {
                    if (isVideoArtifactKind(artifact.kind) ? !allowedVideo : !allowedForVideoFormImage) continue;
                } else {
                    if(isVideoArtifactKind(artifact.kind) ? !allowedVideo : !(String(file.mime_type||'').startsWith('image/') || /\.(png|jpe?g|webp|gif|bmp|tiff?)$/i.test(file.path || '') || isImageRole))continue;
                }
                if(typeof file.size_bytes==='number' && file.size_bytes>runtimeMaxBytes)continue;
                const value=JSON.stringify({artifact_id:artifact.artifact_id,artifact_role:file.role});
                const sizeNote=typeof file.size_bytes==='number' ? ` (${(file.size_bytes/(1024*1024)).toFixed(1)} MiB)` : '';
                if(typeof file.size_bytes==='number'){sizeBytesByChoice.set(value,file.size_bytes);sizeBytesByKey.set(value,file.size_bytes);}
                choices.set(value,`${artifact.kind} · ${artifact.artifact_id.slice(0,8)} · ${file.role}${sizeNote}`);
            }
            for(const slot of mediaSlots){
                const prior=slot.input.value;slot.input.replaceChildren();
                const empty=document.createElement('option');empty.value='';empty.textContent='None';slot.input.appendChild(empty);
                const slotMaxBytes = typeof slot.maxBytes === 'number' ? Math.min(slot.maxBytes, runtimeMaxBytes) : runtimeMaxBytes;
                for(const [value,label] of choices){
                    const sz = sizeBytesByKey.get(value);
                    if (typeof sz === 'number' && sz > slotMaxBytes) continue;
                    const option=document.createElement('option');option.value=value;option.textContent=label;slot.input.appendChild(option);
                }
                // Keep an explicit selected artifact while showing validation; never silently substitute it.
                if(prior && !Array.from(slot.input.options).some(o=>o.value===prior)){const missing=document.createElement('option');missing.value=prior;missing.textContent='Previously selected artifact (refresh validation required)';slot.input.appendChild(missing);}
                slot.input.value=prior;
            }
            validateMediaBudget();
        }catch(e){if(!disposed && token===mediaRevision)errors.textContent=errorToText(e);}
    }
    function render(){
        controls?.dispose();mediaListeners.splice(0).forEach(f=>f());mediaRevision++;mediaSlots=[];media.replaceChildren();
        descriptor=configuredOperations(model).find(d=>d.operation_id===operation.value) || configuredOperations(model)[0];
        operation.value=descriptor.operation_id;
        estimateButton.hidden=descriptor.submission_contract==='video_job';
        // Common request fields and provider options are drawn as one list, in the definition's order,
        // and read back separately so the request keeps its two scopes.
        controls=window.RookModelControls.create(fields,{...descriptor,options:[
            ...(descriptor.request_fields||[]).map(f=>({...f,scope:'request'})),
            ...(descriptor.options||[]).map(f=>({...f,scope:f.scope||'options'}))]},changed);
        common=controls.scope('request');options=controls.scope('options');
        for(const role of descriptor.media||[]) {
            if(useViewport && role.role==='primary_image') {
                media.appendChild(named('Base image is the Rhino viewport preview.'));
                continue;
            }
            const roleName=CONFIGURED_MEDIA_NAMES[role.role] || window.RookModelControls.displayName(role.role);
            const count=role.max_count>1 ? `up to ${role.max_count}${role.ordered ? ', in order' : ''}` : role.min_count>0 ? 'required' : 'optional';
            const group=document.createElement('fieldset'),legend=document.createElement('legend');legend.textContent=`${roleName} (${count})`;group.appendChild(legend);
            for(let index=0;index<role.max_count;index++){
                const label=document.createElement('label');label.appendChild(named(role.max_count>1 ? `${roleName} ${index+1}` : 'Choose from saved images'));
                const input=document.createElement('select');input.dataset.mediaRole=role.role;
                const empty=document.createElement('option');empty.value='';empty.textContent='None';input.appendChild(empty);
                label.appendChild(input);group.appendChild(label);mediaSlots.push({role:role.role,maxBytes:typeof role.max_bytes==='number'?role.max_bytes:null,input});listen(input,'change',changed,mediaListeners);
            }
            media.appendChild(group);
        }
        if(mediaSlots.length){const refresh=document.createElement('button');refresh.type='button';refresh.className='btn-text';refresh.textContent='Refresh image artifacts';listen(refresh,'click',refreshMedia,mediaListeners);media.appendChild(refresh);}
        invalidate();context();setValidation(descriptor.field_errors||[]);
        if(descriptor.selectable===false || descriptor.status==='disabled' || descriptor.pricing_available===false){price.textContent=`Generation unavailable: ${(descriptor.unavailable_reasons||['pricing unavailable']).join(', ')}`;estimateButton.disabled=true;}else estimateButton.disabled=false;
    }
    async function estimate(op){
        if(disposed)throw new Error('Form is no longer active.');
        if(descriptor.selectable===false || descriptor.status==='disabled' || descriptor.pricing_available===false)throw new Error('Operation or pricing unavailable.');
        if(!validateMediaBudget())throw new Error(errors.textContent);
        invalidate();const id=identity(),token=revision;
        price.textContent='Checking estimate…';
        try{
            if(useViewport){
                const capture=capturedViewport;
                if(isCapturingViewport)throw new Error('Wait for the viewport capture to finish.');
                if(!capture?.preview_id)throw new Error('Capture a viewport first.');
                if(!capture.artifact_id){
                    const saved=await bridgeCall('save_viewport_preview',{preview_id:capture.preview_id});
                    if(disposed || token!==revision || capture!==capturedViewport)return null;
                    if(!saved?.artifact_id)throw new Error('Capture the viewport again.');
                    capture.artifact_id=saved.artifact_id;
                }
            }
            const args=buildConfiguredModelRequest(state),key=JSON.stringify(args);
            const data=await bridgeCall(op,args);
            if(disposed || token!==revision || id!==identity() || key!==JSON.stringify(buildConfiguredModelRequest(state)))return null;
            if(typeof data.quote_fingerprint!=='string' || typeof data.max_estimated_cost_usd!=='number')throw new Error('Estimate did not include configured confirmation.');
            quote={data,key,id,revision:token};price.textContent=configuredPriceLabel(data);setValidation([]);return data;
        }catch(e){if(!disposed && token===revision){quote=null;setValidation(e.field_errors||[{field:e.field||'estimate',message:e.message}]);price.textContent='Estimate unavailable.';}throw e;}
    }
    function confirmedRequest(){
        const request=buildConfiguredModelRequest(state);
        if(disposed || !quote || quote.revision!==revision || quote.id!==identity() || quote.key!==JSON.stringify(request))throw new Error('Obtain a fresh estimate before generation.');
        return {...request,quote_fingerprint:quote.data.quote_fingerprint,max_estimated_cost_usd:quote.data.max_estimated_cost_usd};
    }
    listen(operation,'change',()=>{render();onChange();});
    listen(estimateButton,'click',()=>estimate(descriptor.submission_contract==='image_job'?'image_estimate':'estimate_video_job').catch(()=>{}));
    listen(cancelButton,'click',async()=>{
        if(!jobId)return;
        try{const result=await bridgeCall('image_job_cancel',{job_id:jobId});errors.textContent=configuredCancellationNotice(result)||`Image job state: ${result.state}`;}
        catch(e){errors.textContent=`${errorToText(e)} · ${configuredCancellationNotice(e)}`;}
        // Error cancellation envelopes can already have persisted the local stop.
        finally{try{await bridgeCall('image_jobs',{limit:50});const status=await bridgeCall('image_job_status',{job_id:jobId});const notice=configuredCancellationNotice(status);if(notice)errors.textContent=notice;}catch(_){} }
    });
    listen(detachButton,'click',()=>{
        if(!jobId || !detachHandler)return;
        detachHandler();
    });
    render();
    return {request:()=>buildConfiguredModelRequest(state),estimate,confirmedRequest,setValidation,refreshMedia,invalidate,
        viewportChanged(){if(useViewport)changed();},
        setJob(id,onDetach = null){jobId=id;detachHandler=onDetach;operation.disabled=!!id;cancelButton.hidden=!id;detachButton.hidden=!id || !onDetach;},
        hasActiveJob(){return !!jobId;},
        get descriptor(){return descriptor;},
        dispose(){disposed=true;invalidate();mediaRevision++;controls.dispose();mediaListeners.forEach(f=>f());listeners.forEach(f=>f());container.replaceChildren();}};
}

// ─── State ────────────────────────────────────────────────────────

let currentView = "generate";
let generateReferences = [];          // [{ source: "artifact", artifact_id, role, previewSrc, label }]
// `studioSource` carries Studio's source image. New selections are
// durable artifact refs:
//   { source: "artifact", artifact_id, role, previewSrc, label }
// Legacy in-memory states may still carry `{ path, previewSrc, label }`
// and are translated to `input_image_path` until those states disappear.
let studioSource = null;
let studioReferences = [];
let latestArtifactId = null;          // id of the most-recently generated image (Generate view)
let latestArtifactRole = "image";     // active displayed layer/role in Generate view
let latestStudioArtifactId = null;    // same, Studio view
let latestStudioArtifactRole = "image";
let galleryItems = [];                // cached list for modal lookup
let mediaImportJobs = new Map();      // job_id -> latest media import job snapshot
let mediaImportPollers = new Map();   // job_id -> timeout id
let isStartingMediaImport = false;
let modalArtifact = null;             // currently-open gallery item
let modalDisplayRole = null;          // blob role currently rendered in the modal image
const configuredImageForms = {};
let modelCatalog = [];                 // [{ short_name, supported_resolutions, ... }]
const sessionValidationBySecret = new Map();
const providerSecretKeyByProvider = new Map();
let mediaProviderPreference = "auto";
function providerRank(name) {
    if (name === mediaProviderPreference) return 0;
    return ({gemini: 1, fal: 2, vertex_ai: 3})[name] || 4;
}

// The preview stays temporary until a configured image estimate needs an artifact.
let capturedViewport = null;          // { preview_id, file_path, artifact_id?, ... } | null
let isCapturingViewport = false;
let viewportOptionsByValue = new Map(); // select value -> { width, height }

// ─── DOM ──────────────────────────────────────────────────────────

const $ = (id) => document.getElementById(id);
const $$ = (sel) => document.querySelectorAll(sel);

const el = {};
document.addEventListener("DOMContentLoaded", init);

// ─── Navigation ───────────────────────────────────────────────────

function switchView(view) {
    if (currentView === "video" && view !== "video") Video.onLeave();
    if (currentView === "reconstruct" && view !== "reconstruct" && typeof Reconstruct !== "undefined" && Reconstruct && Reconstruct.onLeave) Reconstruct.onLeave();
    currentView = view;
    $$(".nav-btn").forEach(btn => {
        btn.classList.toggle("active", btn.dataset.view === view);
    });
    $$(".view").forEach(v => {
        v.classList.toggle("active", v.id === `${view}-view`);
    });

    if (view === "gallery") {
        loadGallery();
        loadMediaImportJobs();
    }
    if (view === "settings") loadSettingsOverview();
    if (view === "video") loadVideoView();
    if (view === "reconstruct") loadReconstructView();
}

// ─── Generate View ────────────────────────────────────────────────

async function loadViewports() {
    try {
        const data = await bridgeCall("list_views");
        viewportOptionsByValue = new Map();
        const views = data.views || [];
        const activeViewport = views.find(v => v && v.is_active) || views[0] || null;
        const activeCaptureSize = activeViewport
            && Number.isFinite(Number(activeViewport.width))
            && Number.isFinite(Number(activeViewport.height))
            && Number(activeViewport.width) > 0
            && Number(activeViewport.height) > 0
            ? {
                width: Number(activeViewport.width),
                height: Number(activeViewport.height),
            }
            : null;
        if (activeCaptureSize) {
            viewportOptionsByValue.set("", activeCaptureSize);
        }
        // First entry is the "capture whatever is currently on screen"
        // sentinel. Open viewport entries use a stable RhinoView id so
        // the backend captures that exact view's live camera/framing;
        // named views keep using `view_name` because they are saved
        // cameras, not open UI panels with their own pixel size.
        const options = ['<option value="" selected>Active view (live)</option>'];
        views.forEach(v => {
            const label = `${v.name} (${v.width}×${v.height})`;
            const hasSize = Number.isFinite(Number(v.width))
                && Number.isFinite(Number(v.height))
                && Number(v.width) > 0
                && Number(v.height) > 0;
            const optionValue = `view:${v.id}`;
            if (v.id && hasSize) {
                viewportOptionsByValue.set(optionValue, {
                    width: Number(v.width),
                    height: Number(v.height),
                    viewId: v.id,
                });
                options.push(`<option value="${escapeAttr(optionValue)}">${escapeHtml(label)}</option>`);
            }
        });
        (data.named_views || []).forEach(v => {
            const optionValue = `named:${v.name}`;
            if (activeCaptureSize) {
                viewportOptionsByValue.set(optionValue, {
                    width: activeCaptureSize.width,
                    height: activeCaptureSize.height,
                    viewName: v.name,
                });
            }
            options.push(`<option value="${escapeAttr(optionValue)}">${escapeHtml(v.name)} (named)</option>`);
        });
        el.viewportSelect.innerHTML = options.join("");
    } catch (e) {
        el.viewportSelect.innerHTML = `<option value="">${escapeHtml(e.message)}</option>`;
    }
}

async function captureViewport() {
    if (isTextOnlyImageModel(selectedImageModel(el.modelSelect))) {
        return;
    }
    if (isCapturingViewport) {
        return;
    }

    const selectedKey = el.viewportSelect.value || "";
    isCapturingViewport = true;
    capturedViewport = null;
    configuredImageForms.generate?.viewportChanged();
    showStatus("Capturing viewport...", "info");
    el.captureBtn.disabled = true;
    // Hide stale dims caption — the `load` handler re-shows it with
    // the new image's dimensions on success.
    if (el.viewportDimsCaption) el.viewportDimsCaption.classList.add("hidden");

    try {
        const args = {};
        const selectedViewport = viewportOptionsByValue.get(selectedKey);
        if (selectedViewport) {
            if (selectedViewport.viewId) args.view_id = selectedViewport.viewId;
            if (selectedViewport.viewName) args.view_name = selectedViewport.viewName;
        }
        const capture = await bridgeCall("preview_viewport", args);

        if (capture.preview_url) {
            capturedViewport = capture;
            el.previewImage.src = `${capture.preview_url}?ts=${Date.now()}`;
            el.previewImage.style.display = "";
            el.previewPlaceholder.classList.add("hidden");
            // Aspect + dims caption get set by the `load` event handler,
            // where naturalWidth/Height are known.
            hideStatus();
        } else {
            showStatus("Capture produced no preview.", "error");
        }
    } catch (e) {
        showStatus(e.message, "error");
    } finally {
        isCapturingViewport = false;
        if (!capturedViewport) {
            el.previewImage.style.display = "none";
            el.previewPlaceholder.classList.remove("hidden");
        }
        updateGenerateInputMode();
    }
}

async function enhancePrompt() {
    const prompt = el.prompt.value.trim();
    if (!prompt) { showStatus("Please enter a prompt to enhance.", "error"); return; }
    setEnhancing(el.enhanceBtn, el.enhanceText, el.enhanceSpinner, true);
    el.enhanceHint.textContent = "Enhancing...";
    try {
        const artifact = await bridgeCall("enhance_prompt", {
            prompt,
            context: "Rhino 3D architectural/design viewport render"
        });
        const text = readEnhancedPromptFromArtifact(artifact);
        if (text) {
            el.prompt.dataset.originalPrompt = prompt;
            el.prompt.value = text;
            if (tryRenderEnhancedPromptAsJson(text)) {
                el.enhanceHint.textContent = promptEnhancementLabel(artifact) + " Click Edit to modify.";
            } else {
                showPromptAsTextarea();
                el.enhanceHint.textContent = promptEnhancementLabel(artifact) + " Original saved.";
            }
        } else {
            el.enhanceHint.textContent = "Enhancement returned no text.";
        }
    } catch (e) {
        el.enhanceHint.textContent = "Enhancement failed.";
        showStatus(e.message, "error");
    } finally {
        setEnhancing(el.enhanceBtn, el.enhanceText, el.enhanceSpinner, false);
    }
}

// ─── Enhanced-prompt rendering ─────────────────────────────────────
// After a successful enhance, the text provider returns a JSON string. Render it
// as an indented, syntax-highlighted <pre> and hide the textarea. The
// textarea still holds the raw text — it's the source-of-truth that
// `generate` reads — so the swap is visual only.

function tryRenderEnhancedPromptAsJson(text) {
    if (!el.promptJsonPreview) return false;
    let parsed;
    try { parsed = JSON.parse(text); }
    catch { return false; }
    if (parsed === null || typeof parsed !== "object") return false;
    el.promptJsonPreview.innerHTML = syntaxHighlightJson(parsed);
    el.prompt.classList.add("hidden");
    el.promptJsonPreview.classList.remove("hidden");
    if (el.editPromptBtn) el.editPromptBtn.classList.remove("hidden");
    return true;
}

function showPromptAsTextarea() {
    if (el.promptJsonPreview) {
        el.promptJsonPreview.classList.add("hidden");
        el.promptJsonPreview.textContent = "";
    }
    el.prompt.classList.remove("hidden");
    if (el.editPromptBtn) el.editPromptBtn.classList.add("hidden");
}

// Security invariant: matched content is entity-escaped before token
// wrapping, so `<`, `>`, `&` in Gemini-emitted keys/values can never
// break out of the span's text context. Never interpolate matched
// content into an HTML *attribute* (e.g. `data-foo="${match}"`) — `"`
// and `'` are not escaped here because tokens only land inside span
// text, never inside attributes.
function syntaxHighlightJson(obj) {
    const json = JSON.stringify(obj, null, 2)
        .replace(/&/g, "&amp;")
        .replace(/</g, "&lt;")
        .replace(/>/g, "&gt;");
    const highlighted = json.replace(
        /("(\\u[0-9A-Fa-f]{4}|\\[^u]|[^\\"])*"(\s*:)?|\b(true|false|null)\b|-?\d+(?:\.\d*)?(?:[eE][+\-]?\d+)?)/g,
        (match) => {
            let cls = "json-number";
            if (/^"/.test(match)) {
                cls = /:$/.test(match) ? "json-key" : "json-string";
            } else if (/true|false/.test(match)) {
                cls = "json-boolean";
            } else if (/null/.test(match)) {
                cls = "json-null";
            }
            return `<span class="${cls}">${match}</span>`;
        }
    );
    // Promote keys whose value is an object or array to a parent-key
    // class so structural headers visually outrank leaf keys. The
    // tokenizer above can't see across tokens, so this is a second
    // pass: any `json-key` span immediately followed by whitespace +
    // `{` or `[` is rewrapped with the additional class.
    const withHierarchy = highlighted.replace(
        /<span class="json-key">("[^"]+":)<\/span>(\s+[{[])/g,
        '<span class="json-key json-key-parent">$1</span>$2'
    );
    // Wrap each logical line in a block with its JSON depth as a CSS
    // custom property, then strip the leading whitespace.
    //
    // Key-value lines split into <key-prefix> + <value-block> so CSS
    // can use flex layout to align wrapped value text under the
    // value's first character (the prefix stays inline with
    // white-space: nowrap; the value-block wraps within its own flex
    // item width). Non-KV lines (bare brackets, array elements) keep
    // the simpler hanging indent on .json-line itself.
    return withHierarchy.split("\n").map(line => {
        const leading = (line.match(/^ */) || [""])[0].length;
        const depth = Math.floor(leading / 2);
        const content = line.slice(leading);
        const kvMatch = content.match(/^(<span class="json-key[^"]*">"[^"]+":<\/span>\s+)(.+)$/);
        if (kvMatch) {
            return `<div class="json-line json-line-kv" style="--json-depth:${depth}">` +
                   `<span class="json-key-prefix">${kvMatch[1]}</span>` +
                   `<span class="json-value-block">${kvMatch[2]}</span>` +
                   `</div>`;
        }
        return `<div class="json-line" style="--json-depth:${depth}">${content}</div>`;
    }).join("");
}

function updateViewportDimsCaption() {
    if (!el.viewportDimsCaption) return;
    const w = el.previewImage && el.previewImage.naturalWidth;
    const h = el.previewImage && el.previewImage.naturalHeight;
    if (w && h) {
        el.viewportDimsCaption.textContent = `${w} × ${h}`;
        el.viewportDimsCaption.classList.remove("hidden");
    } else {
        el.viewportDimsCaption.classList.add("hidden");
    }
}

function readEnhancedPromptFromArtifact(artifact) {
    // CSP `connect-src 'none'` blocks fetch/XHR against the virtual
    // host, so the blob under role "prompt" isn't reachable from JS.
    // VisionHandler.EnhancePromptAsync copies the enhanced text into
    // the artifact metadata (`metadata.enhanced_prompt`) specifically
    // so bridge consumers can read it without a secondary request.
    if (!artifact || !artifact.metadata) return null;
    const text = artifact.metadata.enhanced_prompt;
    return typeof text === "string" && text.length > 0 ? text : null;
}

function promptEnhancementLabel(artifact) {
    return artifact?.metadata?.provider === "fal"
        ? "Prompt enhanced with fal.ai."
        : "Prompt enhanced.";
}

async function generateImage() {
    if (el.generateBtn.disabled) return;
    const modelError = validateGenerateModelForSubmit(el.modelSelect);
    if (modelError) {
        showStatus(modelError, "error");
        return;
    }
    if (configuredImageForms.generate) return generateConfiguredImage(configuredImageForms.generate, false);
    const prompt = el.prompt.value.trim();
    const model = selectedImageModel(el.modelSelect);
    if (!prompt && !isGeminiLayers(model)) { showStatus("Please enter a prompt.", "error"); return; }

    if (isAsyncImageJobModel(model)) {
        const sourcePath = capturedViewport && capturedViewport.file_path;
        await generateImageJob(prompt, model, sourcePath);
        return;
    }

    await generateSyncImage(prompt, model);
}

async function generateSyncImage(prompt, model) {
    if (window.rookUnknownGoogleImageSubmission && !window.confirm("An earlier Google submission outcome is unknown; a new request may create another billed generation. Submit a deliberately new image?")) return;
    const sourcePath = capturedViewport && capturedViewport.file_path;
    if (!sourcePath) {
        showStatus("Capture a viewport first.", "error");
        return;
    }
    setGenerating(el.generateBtn, el.generateText, el.generateSpinner, true);
    showStatus("Generating image...", "info");
    try {
        const args = {
            prompt,
            input_image_path: sourcePath,
            resolution: el.resolutionSelect.value,
        };
        const aspectRatio = selectedAspectRatio(el.aspectSelect);
        if (aspectRatio) args.aspect_ratio = aspectRatio;
        if (el.modelSelect.value) args.model = el.modelSelect.value;
        if (generateReferences.length > 0) {
            applyImageReferenceArgs(args, generateReferences);
        }

        const artifact = await bridgeCall("generate", args);
        renderGeneratedArtifact(artifact, imageResultNotice(artifact));
    } catch (e) {
        if (model && model.provider_name === "vertex_ai" && (e.message || "").includes("submission outcome is unknown"))
            window.rookUnknownGoogleImageSubmission = true;
        applyImageCredentialWarning(e, model);
        showStatus(imageErrorMessage(e), "error");
    } finally {
        setGenerating(el.generateBtn, el.generateText, el.generateSpinner, false);
    }
}

function layerChipLabel(role, index) {
    if (index === 0 || role === "image") return "Layer 0 (Background)";
    const m = /^layer_(\d+)$/.exec(role || "");
    if (m) return `Layer ${m[1]}`;
    return role || `Layer ${index}`;
}

function renderLayerPreview({ switcherEl, imgEl, containerEl, artifactId, files, initialRole, onSelectRole }) {
    const fileList = Array.isArray(files) && files.length > 0
        ? files
        : [{ role: initialRole || "image" }];
    const activeRole = fileList.some(f => f.role === initialRole)
        ? initialRole
        : (fileList[0]?.role || "image");
    const ts = Date.now();
    const isMulti = fileList.length > 1;

    const applyRole = (role) => {
        if (onSelectRole) onSelectRole(role);
        if (imgEl) {
            imgEl.decoding = "async";
            imgEl.src = `/blob/${encodeURIComponent(artifactId)}/${encodeURIComponent(role)}?ts=${ts}`;
            imgEl.classList?.toggle?.("is-checkerboard", isMulti);
        }
        if (switcherEl) {
            for (const chip of switcherEl.children || []) {
                const pressed = chip.dataset?.layerRole === role;
                chip.setAttribute?.("aria-pressed", pressed ? "true" : "false");
            }
        }
    };

    containerEl?.classList?.toggle?.("is-checkerboard", isMulti);
    if (switcherEl) {
        if (typeof switcherEl.replaceChildren === "function") switcherEl.replaceChildren();
        else if (Array.isArray(switcherEl.children)) switcherEl.children.length = 0;
        if (isMulti && typeof document?.createElement === "function" && typeof switcherEl.appendChild === "function") {
            fileList.forEach((file, index) => {
                const chip = document.createElement("button");
                chip.type = "button";
                chip.className = "layer-chip";
                chip.dataset.layerRole = file.role;
                chip.textContent = layerChipLabel(file.role, index);
                chip.setAttribute?.("aria-pressed", file.role === activeRole ? "true" : "false");
                chip.addEventListener?.("click", () => applyRole(file.role));
                switcherEl.appendChild(chip);
            });
            switcherEl.classList?.remove?.("hidden");
        } else {
            switcherEl.classList?.add?.("hidden");
        }
    }

    applyRole(activeRole);
}

function renderStudioGeneratedArtifact(artifactId, files, mode, successMessage) {
    latestStudioArtifactId = artifactId;
    renderLayerPreview({
        switcherEl: el.studioLayerSwitcher || document.getElementById("studio-layer-switcher"),
        imgEl: el.studioResultImage,
        containerEl: el.studioResultImageContainer || document.getElementById("studio-result-image-container"),
        artifactId,
        files,
        initialRole: "image",
        onSelectRole: role => { latestStudioArtifactRole = role; },
    });
    if (typeof setStudioResultMode === "function") setStudioResultMode(mode || "generate");
    el.studioResultPanel.classList.remove("hidden");
    if (successMessage) showStudioStatus(successMessage, "success");
}

function renderGeneratedArtifact(artifact, successMessage) {
    latestArtifactId = artifact && artifact.artifact_id;
    if (latestArtifactId) {
        renderLayerPreview({
            switcherEl: el.resultLayerSwitcher || document.getElementById("result-layer-switcher"),
            imgEl: el.resultImage,
            containerEl: el.resultImageContainer || document.getElementById("result-image-container"),
            artifactId: latestArtifactId,
            files: artifact.files,
            initialRole: "image",
            onSelectRole: role => { latestArtifactRole = role; },
        });
        el.resultPanel.classList.remove("hidden");
        showStatus(successMessage || "Image generated.", "success");
    } else {
        showStatus("Generation returned no artifact.", "error");
    }
}

async function generateImageJob(prompt, model, sourcePath) {
    setGenerating(el.generateBtn, el.generateText, el.generateSpinner, true);
    showStatus("Starting image job...", "info");
    try {
        const args = {
            prompt,
            resolution: el.resolutionSelect.value,
        };
        if (el.modelSelect.value) args.model = el.modelSelect.value;
        args.input_image_path = sourcePath;
        if (isDirectBanana(model)) {
            args.options = geminiOptions("generate");
            const aspect = selectedAspectRatio(el.aspectSelect);
            if (aspect) args.aspect_ratio = aspect;
        } else args.aspect_ratio = "match_input_image";
        if (generateReferences.length > 0) {
            applyImageReferenceArgs(args, generateReferences);
        }

        const result = await awaitImageJobResult(args, showImageJobStatus);
        renderGeneratedArtifact({ artifact_id: result.result_artifact_id, files: result.files }, imageResultNotice(result));
    } catch (e) {
        applyImageCredentialWarning(e, model);
        showStatus(imageErrorMessage(e), "error");
    } finally {
        setGenerating(el.generateBtn, el.generateText, el.generateSpinner, false);
    }
}

async function awaitImageJobResult(args, statusHandler, onStart, detachControl = null) {
    const start = await bridgeCall("image_generate_start", args);
    if (!start || typeof start.job_id !== "string" || start.job_id.length === 0) {
        throw new Error("Image job did not return a job id.");
    }
    const jobId = start.job_id;
    if (onStart) onStart(jobId);
    let terminal = null;
    let attempt = 0;
    let transientErrors = 0;
    const canDetach = !!(detachControl && typeof detachControl.detach === "function");
    let detachSignal = detachControl && detachControl.promise;
    if (detachControl && !detachSignal && canDetach) {
        let resolveFallback;
        detachSignal = new Promise(resolve => { resolveFallback = resolve; });
        const origDetach = detachControl.detach.bind(detachControl);
        detachControl.detach = () => { origDetach(); resolveFallback(); };
    }
    const isDetached = () => !!(detachControl && detachControl.detached);
    const raceWithDetach = (promise) => {
        if (!detachSignal) return promise;
        if (promise && typeof promise.catch === "function") promise.catch(() => {});
        return Promise.race([promise, detachSignal.then(() => ({ __detached: true }))]);
    };
    while (!isDetached()) {
        let status;
        try {
            status = await raceWithDetach(bridgeCall("image_job_status", { job_id: jobId }));
            if (isDetached() || (status && status.__detached)) return { detached: true, job_id: jobId };
            transientErrors = 0;
        } catch (err) {
            if (isDetached()) return { detached: true, job_id: jobId };
            transientErrors++;
            if (err.code === "invalid_request" || err.field === "job_id" || err.retryable === false) {
                throw err;
            }
            if (!canDetach && transientErrors >= 20) {
                throw err;
            }
            statusHandler({ state: "reconnecting", transient_error: err.message });
            const waitedErr = await raceWithDetach(delay(Math.min(5000, 2500 + transientErrors * 500)));
            if (isDetached() || (waitedErr && waitedErr.__detached)) return { detached: true, job_id: jobId };
            attempt++;
            continue;
        }
        if (!status || typeof status.state !== "string" || status.state.length === 0) {
            throw new Error("Image job returned an invalid status.");
        }
        statusHandler(status);
        if (["complete", "error", "canceled", "cancelled", "interrupted"].includes(status.state)) {
            terminal = status;
            break;
        }
        const pollMs = attempt < 10 ? 1000 : (attempt < 30 ? 2000 : 3000);
        attempt++;
        const waitedPoll = await raceWithDetach(delay(pollMs));
        if (isDetached() || (waitedPoll && waitedPoll.__detached)) return { detached: true, job_id: jobId };
    }
    if (isDetached() && !terminal) {
        return { detached: true, job_id: jobId };
    }
    if (terminal.state !== "complete") {
        const data = terminal.error || {};
        const error = new Error(data.message || `Image job ended with state ${terminal.state}.`);
        error.code = data.code; error.field = data.field; error.retryable = data.retryable;
        copyImageExecutionFields(error, data); copyImageExecutionFields(error, terminal);
        throw error;
    }
    let result = null;
    for (let resultAttempt = 0; ; resultAttempt++) {
        try {
            const fetched = await raceWithDetach(bridgeCall("image_job_result", { job_id: jobId }));
            if (isDetached() || (fetched && fetched.__detached)) return { detached: true, job_id: jobId };
            result = fetched;
            break;
        } catch (err) {
            if (isDetached()) return { detached: true, job_id: jobId };
            if (err && err.retryable === true && resultAttempt < 10) {
                statusHandler({ state: "reconnecting", transient_error: err.message });
                const waitedRes = await raceWithDetach(delay(Math.min(3000, 400 * (resultAttempt + 1))));
                if (isDetached() || (waitedRes && waitedRes.__detached)) return { detached: true, job_id: jobId };
                continue;
            }
            throw err;
        }
    }
    if (!result || !result.result_artifact_id) {
        throw new Error("Image job completed without an artifact.");
    }
    copyImageExecutionFields(result, terminal);
    return result;
}

function showImageJobStatus(status) {
    const state = status && status.state || "unknown";
    if (state === "queued") showStatus("Image job queued...", "info");
    else if (state === "submitting") showStatus("Submitting image job...", "info");
    else if (state === "polling") showStatus("Image job running...", "info");
    else if (state === "reconnecting") showStatus("Reconnecting to image job...", "info");
    else if (state === "materializing") showStatus("Saving generated image...", "info");
    else if (state === "complete") showStatus("Image job complete.", "success");
    else if (state === "cancelled") showStatus("Image job cancelled.", "error");
    else if (state === "error") showStatus("Image job failed.", "error");
    else showStatus(`Image job ${state}...`, "info");
}

function delay(ms) {
    return new Promise(resolve => window.setTimeout(resolve, ms));
}

async function pickReferenceImages(intoList, previewEl, multi, statusHandler, hideHandler) {
    const isStudio = previewEl === el.studioReferencePreview;
    const button = isStudio ? el.studioAddReferenceBtn : el.addReferenceBtn;
    const show = statusHandler || showStatus;
    const hide = hideHandler || hideStatus;
    if (button && button.disabled) return;
    if (button) button.disabled = true;
    show(multi ? "Importing reference images..." : "Importing reference image...", "info");
    try {
        const job = await bridgeCall("start_media_import", {
            picker_mode: multi ? "image_multi" : "image_single",
        });
        if (job && job.created === false) {
            hide();
            return;
        }
        if (!job || job.created !== true || !job.job_id) {
            show("Media import did not create a job.", "error");
            return;
        }
        rememberMediaImportJob(job);
        renderMediaImportJobs();

        const completed = job.state === "complete"
            ? job
            : await awaitMediaImportJob(job.job_id);
        const importedImages = ((completed && completed.files) || [])
            .filter(file => file.artifact_kind === "imported_image" && file.artifact_id)
            .map(referenceFromImportedImage);

        if (importedImages.length === 0) {
            show("Import completed, but no image references were created.", "error");
            return;
        }
        importedImages.forEach(ref => intoList.push(ref));
        renderReferencePreview(intoList, previewEl);
        show(importedImages.length === 1
            ? "Reference image imported."
            : `${importedImages.length} reference images imported.`, "success");
    } catch (e) {
        show(errorToText(e), "error");
    } finally {
        if (button) button.disabled = false;
        if (isStudio) updateStudioInputMode();
        else updateGenerateInputMode();
    }
}

function referenceFromImportedImage(file) {
    return {
        source: "artifact",
        artifact_id: file.artifact_id,
        role: "image",
        previewSrc: `/blob/${encodeURIComponent(file.artifact_id)}/image?ts=${Date.now()}`,
        label: file.basename || "reference image",
    };
}

function renderReferencePreview(list, container) {
    container.innerHTML = list.map((ref, index) => {
        const mime = ref.thumbnail_mime_type || ref.mime_type || "image/jpeg";
        const src = ref.previewSrc || (ref.thumbnail_base64
            ? `data:${mime};base64,${ref.thumbnail_base64}`
            : "");
        const label = ref.label || basename(ref.path) || "reference image";
        return `
            <div class="reference-thumb" title="${escapeAttr(label)}">
                ${src ? `<img src="${src}" alt="reference">` : '<div class="reference-thumb-stub">no preview</div>'}
                <button class="remove-ref" data-index="${index}" title="Remove">&times;</button>
            </div>
        `;
    }).join("");
    container.querySelectorAll(".remove-ref").forEach(btn => {
        btn.addEventListener("click", (e) => {
            e.stopPropagation();
            list.splice(parseInt(btn.dataset.index, 10), 1);
            renderReferencePreview(list, container);
        });
    });
}

// ─── Framing helpers ───────────────────────────────────────────────

function selectedAspectRatio(selectEl) {
    if (!selectEl) return null;
    const value = selectEl.value || "auto";
    return value === "auto" ? null : value;
}

function parseRatio(value) {
    if (!value || value === "auto") return null;
    const parts = String(value).split(":");
    if (parts.length !== 2) return null;
    const width = Number(parts[0]);
    const height = Number(parts[1]);
    if (!Number.isFinite(width) || !Number.isFinite(height) || width <= 0 || height <= 0) {
        return null;
    }
    return {
        aspect: `${width} / ${height}`,
        widthCap: `${Math.max(1, (width / height) * 520)}px`,
    };
}

function setPreviewAspect(container, ratio) {
    container.style.setProperty("--preview-aspect", ratio.aspect);
    container.style.setProperty("--preview-width-cap", ratio.widthCap);
}

function applyImageAspect(container, imageEl) {
    if (!container || !imageEl || !imageEl.naturalWidth || !imageEl.naturalHeight) return;
    setPreviewAspect(container, {
        aspect: `${imageEl.naturalWidth} / ${imageEl.naturalHeight}`,
        widthCap: `${Math.max(1, (imageEl.naturalWidth / imageEl.naturalHeight) * 520)}px`,
    });
}

function applySelectedOutputAspect(container, imageEl, selectEl) {
    if (!container) return;
    const explicit = parseRatio(selectedAspectRatio(selectEl));
    if (explicit) {
        setPreviewAspect(container, explicit);
        return;
    }
    applyImageAspect(container, imageEl);
}

function refreshPreviewFraming() {
    // Generate-preview tracks the SOURCE viewport's aspect (set on image
    // load). The output-aspect dropdown drives the RESULT panel only —
    // changing it should not reshape the captured source preview.
    applySelectedOutputAspect(
        el.studioSourceContainer,
        el.studioSourceImage,
        el.studioAspectSelect);
}

function supportedResolutionsForSelectedModel(selectEl) {
    const selected = selectEl && selectEl.value;
    const entry = modelCatalog.find(m => imageModelOptionValue(m) === selected);
    if (entry && Array.isArray(entry.supported_resolutions) && entry.supported_resolutions.length > 0) {
        return entry.supported_resolutions;
    }
    return ["1K", "2K", "4K"];
}

function populateResolutionSelect(selectEl, values) {
    if (!selectEl) return;
    const previous = selectEl.value || "1K";
    selectEl.innerHTML = values
        .map(r => `<option value="${escapeAttr(r)}">${escapeHtml(r)}</option>`)
        .join("");
    const fallback = values.length > 0 ? values[0] : "";
    selectEl.value = values.includes(previous) ? previous : fallback;
}

function syncResolutionOptions() {
    populateResolutionSelect(
        el.resolutionSelect,
        supportedResolutionsForSelectedModel(el.modelSelect));
    populateResolutionSelect(
        el.studioResolutionSelect,
        supportedResolutionsForSelectedModel(el.studioModelSelect));
}

function imageModelOptionValue(model) {
    return model && (model.short_name || model.model_id) || "";
}

function selectedImageModel(selectEl) {
    const selected = selectEl && selectEl.value;
    if (!selected) return null;
    return modelCatalog.find(m => imageModelOptionValue(m) === selected) || null;
}

function modelMaxReferenceImages(model) {
    return model ? Number(model.max_reference_images || 0) : 0;
}

function normalizeImageModelDescriptor(m) {
    const cap = m.capability || {};
    return {
        model_id: m.model_id || "",
        short_name: m.short_name || m.model_id || "",
        label: cap.name || m.label || m.model_id || "",
        provider_name: m.provider_name || "",
        pricing_source: m.pricing_source || "",
        pricing_kind: m.pricing_kind || null,
        credential_availability: m.credential_availability || "available_but_unverified",
        credential_message: m.credential_message || "",
        fallback_available: m.fallback_available || null,
        credential_secret_key: m.credential_secret_key || "",
        operations: configuredOperations(m),
        submission_mode: m.submission_mode || "sync",
        supported_resolutions: cap.resolutions || m.supported_resolutions || [],
        aspect_ratios: cap.aspect_ratios || [],
        supports_image_to_image: cap.supports_image_to_image !== false,
        supports_text_to_image: cap.supports_text_to_image !== false,
        max_reference_images: Number(cap.max_reference_images || m.max_reference_images || 0),
    };
}

function normalizeLegacyAvailableModel(m) {
    return {
        model_id: m.model_id || m.short_name || "",
        short_name: m.short_name || m.model_id || "",
        label: m.label || m.short_name || m.model_id || "",
        provider_name: m.provider_name || "gemini",
        pricing_source: m.pricing_source || "",
        pricing_kind: m.pricing_kind || null,
        credential_availability: m.credential_availability || "available_but_unverified",
        credential_message: m.credential_message || "",
        fallback_available: m.fallback_available || null,
        credential_secret_key: m.credential_secret_key || "",
        operations: configuredOperations(m),
        submission_mode: m.submission_mode || "sync",
        supported_resolutions: m.supported_resolutions || [],
        aspect_ratios: m.aspect_ratios || [],
        supports_image_to_image: m.supports_image_to_image !== false,
        supports_text_to_image: m.supports_text_to_image !== false,
        max_reference_images: Number(m.max_reference_images || 0),
    };
}

function isAsyncImageJobModel(model) {
    return !!model && model.submission_mode === "async_image_job";
}

function isTextOnlyImageModel(model) {
    return model?.supports_image_to_image === false && model.supports_text_to_image === true;
}

function isSourceImageAsyncImageModel(model) {
    return isAsyncImageJobModel(model)
        && model.supports_image_to_image !== false;
}

function rememberProviderSecretKeys(providers) {
    providerSecretKeyByProvider.clear();
    const list = Array.isArray(providers) ? providers : [];
    list.forEach(provider => {
        const providerName = provider.provider_name || "";
        const secrets = Array.isArray(provider.secrets) ? provider.secrets : [];
        const primary = secrets.find(s => s && s.is_required !== false) || secrets[0];
        if (providerName && primary && primary.key) {
            providerSecretKeyByProvider.set(providerName, primary.key);
        }
    });
}

function primaryCredentialAvailability(model) {
    const base = model.credential_availability || "available_but_unverified";
    if (base === "missing_required_secret") return base;

    const providerName = model.provider_name || "";
    const secretKey = model.credential_secret_key || providerSecretKeyByProvider.get(providerName);
    if (!providerName || !secretKey) return base;

    const overlay = sessionValidationBySecret.get(secretOverlayKey(providerName, secretKey));
    if (overlay === "invalid") return "invalid_credential";
    if (overlay === "valid") return "available";
    if (overlay === "inconclusive" && base !== "missing_required_secret") {
        return "available_with_inconclusive_validation";
    }
    return base;
}

function hasImageFallback(model) {
    const fallback = model && model.fallback_available;
    const targets = {
        "gemini-3.1-flash-image": "fal-ai/nano-banana-2",
        "gemini-3-pro-image": "fal-ai/nano-banana-pro",
        "gemini-3.1-flash-image-preview": "fal-ai/nano-banana-2",
        "gemini-3-pro-image-preview": "fal-ai/nano-banana-pro",
        "nano-banana-2": "fal-ai/nano-banana-2",
        "nano-banana-pro": "fal-ai/nano-banana-pro"
    };
    return !!fallback && model.provider_name === "gemini" && fallback.provider_name === "fal"
        && targets[model.model_id] === fallback.model_id;
}

function hasAvailableImageFallback(model) {
    return hasImageFallback(model) && model.fallback_available.credential_availability !== "missing_required_secret";
}

function imageModelCredentialGuidance(model) {
    return hasImageFallback(model) ? "Configure a Gemini or fal.ai key before using this model."
        : `${providerDisplayName(model.provider_name)} key is required before using this model.`;
}

function effectiveCredentialAvailability(model) {
    const primary = primaryCredentialAvailability(model);
    if (primary === "missing_required_secret" && hasAvailableImageFallback(model)) {
        return primaryCredentialAvailability(model.fallback_available);
    }
    return primary;
}

function copyVideoExecutionFields(target, source) {
    if (!source) return target;
    for (const key of ["detail_code", "requested_provider", "requested_model", "effective_provider", "effective_model", "video_route", "credential_failure", "submission_outcome_unknown", "stop_persistence", "execution_stopped", "cleanup", "cleanup_persistence", "warnings", "effective_estimated_cost_usd", "effective_pricing_source", "source_preparation", "source_preparation_error", "preparation_detail", "framing_mode", "action", "cancellation", "configured_fal_execution", "field_errors", "job_id", "state"]) {
        if (Object.prototype.hasOwnProperty.call(source, key)) target[key] = source[key];
    }
    return target;
}
function applyVideoEvidence(data) {
    if (!data || !data.credential_failure) return;
    const evidence = data.credential_failure;
    const expected = data.effective_provider === "veo" ? "gemini" : data.effective_provider;
    if (evidence.provider === expected && evidence.kind === "rejected") markProviderCredentialInvalid(expected);
}
function videoExecutionNotice(data) {
    if (!data) return "";
    const parts = [];
    const cancellation = configuredCancellationNotice(data); if (cancellation) parts.push(cancellation);
    if (data.effective_provider) parts.push(`${providerDisplayName(data.effective_provider === "veo" ? "gemini" : data.effective_provider)} · ${data.effective_model || ""}`);
    if (typeof data.effective_estimated_cost_usd === "number") parts.push(`Estimated $${data.effective_estimated_cost_usd.toFixed(2)}`);
    if (data.video_route) {
        const reason = data.video_route.fallback_reason || data.video_route.reason;
        const labels = {
            gemini_key_missing: "Google key missing", gemini_key_rejected: "Google key rejected",
            google_not_accepted: "Google request not accepted; connection unavailable",
            fal_unavailable: "fal.ai unavailable for this request",
            fal_key_missing: "fal.ai key missing", fal_key_rejected: "fal.ai key rejected"
        };
        parts.push(`Fallback: ${labels[reason] || "Requested route unavailable"}`);
    }
    if (data.credential_failure && data.credential_failure.kind === "missing") parts.push(`${providerDisplayName(data.credential_failure.provider)} key missing; configure it in Settings.`);
    if (data.execution_stopped && ["pending", "failed"].includes(data.stop_persistence)) parts.push(`Execution stopped · stop persistence ${data.stop_persistence}`);
    if (data.submission_outcome_unknown) parts.push("Submission outcome unknown; inspect history before deliberately starting another job.");
    if (data.cleanup) parts.push(`Remote cleanup: ${data.cleanup}; accepted work may still incur charges.`);
    if ((data.warnings || []).includes("artifact_marker_pending")) parts.push("Video saved; publication marker repair pending.");
    return parts.join(" · ");
}

function copyImageExecutionFields(target, source) {
    if (!source) return target;
    for (const key of ["provider", "model", "image_route", "credential_failure", "fal_dispatch_state", "cancellation", "configured_fal_execution", "field_errors",
        "fallback_model", "fallback_provider", "requires_quote_confirmation"]) {
        if (Object.prototype.hasOwnProperty.call(source, key)) target[key] = source[key];
    }
    return target;
}

function hasStructuredImageContext(error) {
    return !!error && ((error.provider === "fal"
        && ["fal-ai/nano-banana-2", "fal-ai/nano-banana-pro"].includes(error.model))
        || (error.provider === "gemini"
        && ["gemini-3.1-flash-image", "gemini-3-pro-image", "gemini-3.1-flash-image-preview", "gemini-3-pro-image-preview"].includes(error.model)));
}

function applyImageCredentialWarning(error, model) {
    if (hasStructuredImageContext(error)) {
        const evidence = error.credential_failure;
        if (evidence && evidence.provider === error.provider && evidence.kind === "rejected") {
            markProviderCredentialInvalid(evidence.provider);
        }
        return;
    }
    if (model && isCredentialFailureMessage(error.message)) markProviderCredentialInvalid(model.provider_name);
}

function imageErrorMessage(error) {
    if (error?.requires_quote_confirmation && error.fallback_model)
        return "Google didn't accept the job. Select " + error.fallback_model + " on fal.ai to review its quote.";
    const evidence = error && error.credential_failure;
    if (hasStructuredImageContext(error) && evidence && evidence.provider === error.provider && evidence.kind === "missing") {
        return providerDisplayName(evidence.provider) + " API key is not configured. Configure it in Settings.";
    }
    if (hasStructuredImageContext(error)) {
        const route = error.image_route;
        const fallback = route && route.requested_provider === "gemini" && route.effective_provider === "fal";
        const beforeSend = fallback && route.generation_dispatch_attempted === false && error.fal_dispatch_state === "not_started";
        const context = beforeSend ? "fal.ai fallback failed before sending"
            : fallback ? "fal.ai fallback" : providerDisplayName(error.provider);
        return context + ": " + error.message;
    }
    return error.message;
}

function imageResultNotice(result) {
    const route = result && (result.image_route || (result.metadata && result.metadata.image_route));
    const target = route && ({
        "gemini-3.1-flash-image": "fal-ai/nano-banana-2",
        "gemini-3-pro-image": "fal-ai/nano-banana-pro",
        "gemini-3.1-flash-image-preview": "fal-ai/nano-banana-2",
        "gemini-3-pro-image-preview": "fal-ai/nano-banana-pro"
    })[route.requested_model];
    return route && route.requested_provider === "gemini" && route.effective_provider === "fal"
        && target && route.effective_model === target && route.generation_dispatch_attempted === true
        ? "Generated with fal.ai" : "Image generated.";
}

function markProviderCredentialInvalid(providerName) {
    const secretKey = providerSecretKeyByProvider.get(providerName || "");
    if (!providerName || !secretKey) return;
    sessionValidationBySecret.set(secretOverlayKey(providerName, secretKey), "invalid");
    populateImageModelDropdowns(modelCatalog);
}

function isCredentialFailureMessage(message) {
    const text = String(message || "").toLowerCase();
    return text.includes("api key")
        || text.includes("credential")
        || text.includes("auth")
        || text.includes("unauthorized")
        || text.includes("forbidden")
        || text.includes("permission denied");
}

function validateGenerateModelForSubmit(selectEl) {
    const model = selectedImageModel(selectEl);
    // Allow the embedded defaults only when no model catalog is available.
    if (!model) return modelCatalog.length ? "Select a model that accepts a viewport image." : null;
    if (model.supports_image_to_image === false) return "This model cannot use a viewport image.";
    if (isCapturingViewport)
        return "Wait for the viewport capture to finish.";
    const availability = effectiveCredentialAvailability(model);
    if (availability === "missing_required_secret") {
        return imageModelCredentialGuidance(model);
    }
    // Configured forms validate the captured preview before estimating.
    if (!configuredImageForms.generate && !(capturedViewport && capturedViewport.file_path)) {
        return "Capture a viewport first.";
    }
    return null;
}

function validateStudioModelForSubmit(selectEl) {
    const model = selectedImageModel(selectEl);
    if (!model) return modelCatalog.length ? "Select an image model." : null;
    const availability = effectiveCredentialAvailability(model);
    if (availability === "missing_required_secret") {
        return imageModelCredentialGuidance(model);
    }
    if (model.supports_image_to_image === false && !isTextOnlyImageModel(model)) {
        return "Selected model is incompatible with Studio source-image editing.";
    }
    return null;
}

function restoreSelectValueIfSelectable(selectEl, value) {
    if (!selectEl || !value) return;
    for (const option of selectEl.options) {
        if (option.value === value && !option.disabled) {
            selectEl.value = value;
            return;
        }
    }
}

function shouldDisableGenerateModel(model) {
    return effectiveCredentialAvailability(model) === "missing_required_secret";
}

function shouldDisableStudioModel(model) {
    return shouldDisableGenerateModel(model)
        || (model.supports_image_to_image === false && !isTextOnlyImageModel(model));
}

function buildImageModelOption(model, disabled) {
    const availability = effectiveCredentialAvailability(model);
    const provider = model.provider_name ? ` · ${providerDisplayName(model.provider_name)}` : "";
    const fallback = hasImageFallback(model)
        ? hasAvailableImageFallback(model) ? " · fal.ai fallback configured" : " · fal.ai fallback not configured" : "";
    const warningProvider = primaryCredentialAvailability(model) === "missing_required_secret" && hasAvailableImageFallback(model)
        ? "fal.ai " : "";
    const warning = availability === "invalid_credential" ? ` · ${warningProvider}credential warning` : "";
    const blocker = availability === "missing_required_secret"
        ? hasImageFallback(model) ? " · configure Gemini or fal.ai key" : " · configure key" : "";
    return `<option value="${escapeAttr(imageModelOptionValue(model))}"${disabled ? " disabled" : ""}>${escapeHtml(model.label || model.model_id)}${escapeHtml(provider + fallback + warning + blocker)}</option>`;
}

function isGeminiLayers(model) {
    return model?.model_id === "gemini-nano-banana-3/layer-decomposition";
}

function isDirectBanana(model) {
    return model?.model_id === "gemini-nano-banana-3" || isGeminiLayers(model);
}

function syncGeminiOptions(view, model) {
    const panel = document.getElementById(view + "-gemini-controls");
    if (!panel) return;
    panel.classList.toggle("hidden", !isDirectBanana(model));
    if (!isDirectBanana(model) || panel.dataset.model === model.model_id) return;
    panel.dataset.model = model.model_id;
    panel.replaceChildren();
    function choice(key, label, values) {
        const group = document.createElement("div");
        group.className = "option-group";
        const title = document.createElement("label");
        title.className = "select-label";
        title.textContent = label;
        const select = document.createElement("select");
        select.id = view + "-" + key;
        title.htmlFor = select.id;
        select.dataset.option = key;
        for (const value of values) select.add(new Option(value, value));
        const wrapper = document.createElement("div");
        wrapper.className = "select-wrapper";
        wrapper.append(select);
        group.append(title, wrapper);
        panel.append(group);
        return select;
    }
    if (isGeminiLayers(model)) {
        choice("num_layers", "PNG layers", ["3", "4", "5", "6"]).value = "4";
    } else {
        const bg = choice("background", "Background", ["auto", "transparent", "opaque"]);
        const fmt = choice("output_format", "Format", ["png", "jpeg"]);
        bg.onchange = () => {
            fmt.disabled = bg.value === "transparent";
            if (fmt.disabled) fmt.value = "png";
        };
    }
    choice("thinking_level", "Thinking", ["minimal", "medium", "high"]).value = "medium";
}

function geminiOptions(view) {
    const options = {};
    for (const select of document.querySelectorAll("#" + view + "-gemini-controls select")) {
        const key = select.dataset.option;
        options[key] = key === "num_layers" ? Number(select.value) : select.value;
    }
    return options;
}

function updateGenerateInputMode() {
    const model = selectedImageModel(el.modelSelect);
    syncGeminiOptions("generate", model);
    const textOnly = isTextOnlyImageModel(model);
    const maxReferences = model ? Number(model.max_reference_images || 0) : 0;
    const disableReferenceControls = textOnly || maxReferences === 0;
    const generateView = document.getElementById("generate-view");
    if (generateView) {
        generateView.classList.toggle("generate-input-disabled", textOnly);
    }

    const disableCaptureControls = textOnly || isCapturingViewport;
    if (el.captureBtn) el.captureBtn.disabled = disableCaptureControls;
    if (el.viewportSelect) el.viewportSelect.disabled = disableCaptureControls;
    if (el.addReferenceBtn) el.addReferenceBtn.disabled = disableReferenceControls;
    if (el.clearReferencesBtn) el.clearReferencesBtn.disabled = disableReferenceControls;

    if (disableReferenceControls && generateReferences.length > 0) {
        generateReferences = [];
        renderReferencePreview(generateReferences, el.referencePreview);
    }
}

function updateStudioInputMode() {
    const model = selectedImageModel(el.studioModelSelect);
    syncGeminiOptions("studio", model);
    document.getElementById("studio-text-only-hint")?.classList.toggle("hidden", !isTextOnlyImageModel(model));
    const maxReferences = model ? Number(model.max_reference_images || 0) : 0;
    const disableReferenceControls = maxReferences === 0;
    if (el.studioAddReferenceBtn) el.studioAddReferenceBtn.disabled = disableReferenceControls;
    if (el.studioClearReferencesBtn) el.studioClearReferencesBtn.disabled = disableReferenceControls;

    if (disableReferenceControls && studioReferences.length > 0) {
        studioReferences = [];
        renderReferencePreview(studioReferences, el.studioReferencePreview);
    }
}

function populateImageModelDropdowns(models) {
    const generateModelValue = el.modelSelect && el.modelSelect.value;
    const studioModelValue = el.studioModelSelect && el.studioModelSelect.value;
    // Put configured accounts first. Keep the user's current explicit selection.
    const rank = m => (primaryCredentialAvailability(m) === "missing_required_secret" ? 20 : 0)
        + providerRank(m.provider_name) + (/nano-banana-3$/.test(m.model_id) ? 0 : 5);
    models = [...models].sort((a, b) => rank(a) - rank(b));
    const generateOptions = models.filter(m => m.supports_image_to_image !== false)
        .map(m => buildImageModelOption(m, shouldDisableGenerateModel(m))).join("")
        || '<option value="" disabled selected>No models accept a viewport image</option>';
    const studioOptions = models.map(m => buildImageModelOption(m, shouldDisableStudioModel(m))).join("");
    if (el.modelSelect) el.modelSelect.innerHTML = generateOptions;
    if (el.studioModelSelect) el.studioModelSelect.innerHTML = studioOptions;
    restoreSelectValueIfSelectable(el.modelSelect, generateModelValue);
    restoreSelectValueIfSelectable(el.studioModelSelect, studioModelValue);
    syncResolutionOptions();
    updateGenerateInputMode();
    updateStudioInputMode();
    syncConfiguredImageForms();
}

async function loadImageModels() {
    try {
        const data = await bridgeCall("list_image_models");
        showCatalogDiagnostics("image", data.catalog_diagnostics);
        if (Array.isArray(data.models) && data.models.length > 0) {
            modelCatalog = data.models.map(normalizeImageModelDescriptor);
            populateImageModelDropdowns(modelCatalog);
            return true;
        }
    } catch (e) {
        // Legacy fallback remains below via get_settings_overview.available_models.
    }
    return false;
}

// ─── Studio View ──────────────────────────────────────────────────

async function studioLoadImage() {
    showStudioStatus("Importing source image...", "info");
    el.studioUploadBtn.disabled = true;
    try {
        const job = await bridgeCall("start_media_import", {
            picker_mode: "image_single",
        });
        if (job && job.created === false) {
            hideStudioStatus();
            return;
        }
        if (!job || job.created !== true || !job.job_id) {
            showStudioStatus("Media import did not create a job.", "error");
            return;
        }
        rememberMediaImportJob(job);
        renderMediaImportJobs();

        const completed = job.state === "complete"
            ? job
            : await awaitMediaImportJob(job.job_id);
        const imported = ((completed && completed.files) || [])
            .find(file => file.artifact_kind === "imported_image" && file.artifact_id);

        if (!imported) {
            showStudioStatus("Import completed, but no image artifact was created.", "error");
            return;
        }

        applyStudioSource({
            source: "artifact",
            artifact_id: imported.artifact_id,
            role: "image",
            previewSrc: `/blob/${encodeURIComponent(imported.artifact_id)}/image?ts=${Date.now()}`,
            label: imported.basename || "imported image",
        });
        hideStudioStatus();
    } catch (e) {
        showStudioStatus(e.message, "error");
    } finally {
        el.studioUploadBtn.disabled = false;
    }
}

async function studioCaptureDepth() {
    showStudioStatus("Capturing depth map...", "info");
    el.studioCaptureDepthBtn.disabled = true;
    try {
        const artifact = await bridgeCall("capture_depth", {});
        if (!artifact || !artifact.artifact_id || !artifact.file_path) {
            showStudioStatus("Depth capture returned no artifact.", "error");
            return;
        }
        const previewSrc = `/blob/${encodeURIComponent(artifact.artifact_id)}/image?ts=${Date.now()}`;
        const mode = artifact.metadata && artifact.metadata.resolved_mode;
        applyStudioSource({
            source: "artifact",
            artifact_id: artifact.artifact_id,
            role: "image",
            previewSrc,
            label: mode ? `depth map (${mode})` : "depth map",
        });
        hideStudioStatus();
    } catch (e) {
        showStudioStatus(e.message, "error");
    } finally {
        el.studioCaptureDepthBtn.disabled = false;
    }
}

function applyStudioSource(src) {
    studioSource = src;
    if (src.previewSrc) {
        el.studioSourceImage.src = src.previewSrc;
        el.studioSourcePlaceholder.classList.add("hidden");
        applySelectedOutputAspect(
            el.studioSourceContainer,
            el.studioSourceImage,
            el.studioAspectSelect);
    } else {
        el.studioSourceImage.src = "";
        el.studioSourcePlaceholder.classList.remove("hidden");
        if (el.studioSourceContainer) {
            el.studioSourceContainer.style.removeProperty("--preview-aspect");
            el.studioSourceContainer.style.removeProperty("--preview-width-cap");
        }
    }
    if (el.studioSourceLabel) {
        if (src.label) {
            el.studioSourceLabel.textContent = src.label;
            el.studioSourceLabel.classList.remove("hidden");
        } else {
            el.studioSourceLabel.classList.add("hidden");
        }
    }
    updateStudioOperationsEnabled();
}

function clearStudioSource() {
    studioSource = null;
    el.studioSourceImage.src = "";
    el.studioSourcePlaceholder.classList.remove("hidden");
    if (el.studioSourceContainer) {
        el.studioSourceContainer.style.removeProperty("--preview-aspect");
        el.studioSourceContainer.style.removeProperty("--preview-width-cap");
    }
    if (el.studioSourceLabel) {
        el.studioSourceLabel.textContent = "";
        el.studioSourceLabel.classList.add("hidden");
    }
    updateStudioOperationsEnabled();
}

function basename(path) {
    if (!path) return "";
    const parts = String(path).split(/[\\/]/);
    return parts[parts.length - 1] || path;
}

// ─── Studio: Pick from Gallery ────────────────────────────────────

const STUDIO_SOURCE_KINDS = ["generated_image", "imported_image", "captured_viewport", "preprocessed_image"];
let studioPickerArtifactsById = {};

async function openStudioPicker() {
    if (!el.studioPickerModal || !el.studioPickerGrid) return;
    studioPickerArtifactsById = {};
    el.studioPickerGrid.innerHTML = '<div class="gallery-empty"><span>Loading…</span></div>';
    el.studioPickerModal.classList.remove("hidden");
    try {
        // list_artifacts filters by a SINGLE kind; fan out one call per kind and merge.
        const results = await Promise.all(STUDIO_SOURCE_KINDS.map(
            k => bridgeCall("list_artifacts", { kind: k, limit: 100 }).catch(() => ({ artifacts: [] }))));
        const artifacts = results.flatMap(r => (r && r.artifacts) || []);
        artifacts.forEach(a => { studioPickerArtifactsById[a.artifact_id] = a; });
        el.studioPickerGrid.innerHTML = artifacts.length
            ? artifacts.map(a =>
                `<button class="reconstruct-picker-cell" data-artifact-id="${escapeAttr(a.artifact_id)}"><img src="/blob/${encodeURIComponent(a.artifact_id)}/image" alt="${escapeAttr(a.kind)}"/></button>`).join("")
            : '<div class="gallery-empty"><span>No images yet</span></div>';
    } catch (e) {
        el.studioPickerGrid.innerHTML = '<div class="gallery-empty"><span>Failed to load images</span></div>';
    }
}

function closeStudioPicker() {
    if (el.studioPickerModal) el.studioPickerModal.classList.add("hidden");
}

function selectStudioPickerArtifact(artifactId) {
    const a = studioPickerArtifactsById[artifactId];
    if (!a) return;
    applyStudioSource({
        source: "artifact",
        artifact_id: a.artifact_id,
        role: "image",
        previewSrc: `/blob/${encodeURIComponent(a.artifact_id)}/image?ts=${Date.now()}`,
        label: a.kind,
    });
    closeStudioPicker();
}

// ─── Studio: operation-aware result panel ─────────────────────────

// Switch the shared Studio result panel between generation and operation
// presentation. For an operation result (e.g. background removal) the title
// reflects the operation and the generation-specific actions ("New Generation")
// are hidden in favor of the result-reuse actions — no stale "Generated" copy.
function setStudioResultMode(mode) {
    const isOp = mode === "background_removed";
    if (el.studioResultTitle) el.studioResultTitle.textContent = isOp ? "Background removed" : "Generated";
    if (el.studioResultGenActions) el.studioResultGenActions.classList.toggle("hidden", isOp);
    if (el.studioResultOpActions) el.studioResultOpActions.classList.toggle("hidden", !isOp);
}

function studioUseResultAsSource() {
    if (!latestStudioArtifactId) return;
    const role = latestStudioArtifactRole || "image";
    applyStudioSource({
        source: "artifact",
        artifact_id: latestStudioArtifactId,
        role,
        previewSrc: `/blob/${encodeURIComponent(latestStudioArtifactId)}/${encodeURIComponent(role)}?ts=${Date.now()}`,
        label: "background removed",
    });
}

async function studioOpenResultInGallery() {
    if (!latestStudioArtifactId) return;
    const id = latestStudioArtifactId;
    switchView("gallery");
    await loadGallery();
    await openArtifactModal(id);
}

async function studioSendResultToReconstruct() {
    if (!latestStudioArtifactId) return;
    try {
        const artifact = await bridgeCall("get_artifact", { artifact_id: latestStudioArtifactId });
        if (artifact && artifact.artifact_id) Reconstruct.presetSource(artifact, latestStudioArtifactRole || "image");
    } catch (e) {
        showStudioStatus(e.message, "error");
    }
}

// ─── Studio: Remove Background operation ──────────────────────────

function showStudioOperationStatus(text, kind) {
    if (!el.studioOperationStatus) return;
    el.studioOperationStatus.textContent = text;
    el.studioOperationStatus.className = "status-message " + (kind || "info");
}

// Remove Background is enabled only for an artifact-backed source. Path-only /
// transient sources are not-ready (the backend op is artifact-only; we do not
// auto-materialize). Recompute on every source change.
function updateStudioOperationsEnabled() {
    const ready = !!(studioSource && studioSource.artifact_id);
    if (el.studioRemoveBgBtn) {
        el.studioRemoveBgBtn.disabled = !ready;
        el.studioRemoveBgBtn.title = ready
            ? "Remove the background from the source image"
            : "Load or pick a source image first";
    }
}

async function studioRemoveBackground() {
    if (!(studioSource && studioSource.artifact_id)) {
        showStudioOperationStatus("Load or pick a source image first.", "error");
        return;
    }
    el.studioRemoveBgBtn.disabled = true;
    showStudioOperationStatus("Removing background…", "info");
    let acceptedJobId = null;
    try {
        const job = await reconstructionBridgeCall("remove_background", {
            source_artifact_id: studioSource.artifact_id,
            source_role: studioSource.role || "image",
        });
        const jobId = job && job.job_id;
        if (!jobId) {
            showStudioOperationStatus("Background removal did not start.", "error");
            return;
        }
        acceptedJobId = jobId;
        const resultArtifactId = await awaitStudioRemoveBackground(jobId);
        if (!resultArtifactId) {
            showStudioOperationStatus("Background removal returned no artifact.", "error");
            return;
        }
        renderStudioGeneratedArtifact(resultArtifactId, [{ role: "image" }], "background_removed", null);
        showStudioOperationStatus("Background removed.", "success");
    } catch (e) {
        if (e && e.details && (e.details.disposition === "unknown" || e.details.disposition === "accepted" || e.details.job_id) && Reconstruct && Reconstruct.reportUncertainJob) {
            Reconstruct.reportUncertainJob(e.details.job_id || acceptedJobId || null, errorToText(e), e.details.disposition || "unknown");
        } else if (acceptedJobId && !(e && e.terminalJobFailure) && Reconstruct && Reconstruct.reportUncertainJob) {
            Reconstruct.reportUncertainJob(acceptedJobId, errorToText(e), "accepted");
        }
        showStudioOperationStatus(errorToText(e), "error");
    } finally {
        updateStudioOperationsEnabled();
    }
}

// Poll the reconstruction job to terminal; return result_artifact_id on success.
async function awaitStudioRemoveBackground(jobId) {
    for (let attempt = 0; attempt < 600; attempt++) {
        const status = await reconstructionBridgeCall("job_status", { job_id: jobId });
        const job = status.job || status;
        const state = job && job.state;
        if (state === "queued") showStudioOperationStatus("Background removal queued…", "info");
        else if (state === "submitting") showStudioOperationStatus("Submitting…", "info");
        else if (state === "materializing") showStudioOperationStatus("Saving result…", "info");
        else if (state === "polling" || !state) showStudioOperationStatus("Removing background…", "info");
        if (state === "complete") return (job && job.result_artifact_id) || null;
        if (state === "cancelled") {
            const err = new Error("Background removal cancelled.");
            err.terminalJobFailure = true;
            throw err;
        }
        if (state === "error") {
            const recoverable = Boolean(job && job.error && job.error.details && job.error.details.poll_recoverable === true);
            const err = new Error(recoverable ? "Background removal provider temporarily unavailable." : "Background removal failed.");
            if (!recoverable) err.terminalJobFailure = true;
            throw err;
        }
        await delay(1000);
    }
    throw new Error("Background removal timed out.");
}

async function studioEnhancePrompt() {
    const prompt = el.studioPrompt.value.trim();
    if (!prompt && !isGeminiLayers(selectedImageModel(el.studioModelSelect))) { showStudioStatus("Please enter a prompt.", "error"); return; }
    setEnhancing(el.studioEnhanceBtn, el.studioEnhanceText, el.studioEnhanceSpinner, true);
    el.studioEnhanceHint.textContent = "Enhancing...";
    try {
        const artifact = await bridgeCall("enhance_prompt", {
            prompt,
            context: "Image transformation and generation"
        });
        const text = readEnhancedPromptFromArtifact(artifact);
        if (text) {
            el.studioPrompt.dataset.originalPrompt = prompt;
            el.studioPrompt.value = text;
            el.studioEnhanceHint.textContent = promptEnhancementLabel(artifact);
        } else {
            el.studioEnhanceHint.textContent = "Enhancement returned no text.";
        }
    } catch (e) {
        el.studioEnhanceHint.textContent = "Enhancement failed.";
        showStudioStatus(e.message, "error");
    } finally {
        setEnhancing(el.studioEnhanceBtn, el.studioEnhanceText, el.studioEnhanceSpinner, false);
    }
}

async function studioGenerate() {
    if (el.studioGenerateBtn.disabled) return;
    if (configuredImageForms.studio) return generateConfiguredImage(configuredImageForms.studio, true);
    if (window.rookUnknownGoogleImageSubmission && !window.confirm("An earlier Google submission outcome is unknown; a new request may create another billed generation. Submit a deliberately new image?")) return;
    const prompt = el.studioPrompt.value.trim();
    if (!prompt && !isGeminiLayers(selectedImageModel(el.studioModelSelect))) { showStudioStatus("Please enter a prompt.", "error"); return; }
    const modelError = validateStudioModelForSubmit(el.studioModelSelect);
    if (modelError) {
        showStudioStatus(modelError, "error");
        return;
    }
    const model = selectedImageModel(el.studioModelSelect);
    const textOnly = isTextOnlyImageModel(model);
    if (!textOnly && !hasStudioSourceImage()) {
        showStudioStatus("Load a source image first.", "error");
        return;
    }
    setGenerating(el.studioGenerateBtn, el.studioGenerateText, el.studioGenerateSpinner, true);
    showStudioStatus("Generating image...", "info");

    try {
        const args = {
            prompt,
            resolution: el.studioResolutionSelect.value,
        };
        if (!textOnly) applyStudioSourceArgs(args);
        if (isDirectBanana(model)) args.options = geminiOptions("studio");
        const aspectRatio = selectedAspectRatio(el.studioAspectSelect);
        if (aspectRatio) args.aspect_ratio = aspectRatio;
        if (el.studioModelSelect.value) args.model = el.studioModelSelect.value;
        if (!textOnly && modelMaxReferenceImages(model) > 0 && studioReferences.length > 0) {
            applyStudioReferenceArgs(args);
        }

        // Only the job endpoint accepts prompt-only requests, including sync providers.
        if (textOnly || isAsyncImageJobModel(model)) {
            await studioGenerateImageJob(args, model);
            return;
        }

        const artifact = await bridgeCall("generate", args);
        if (artifact && artifact.artifact_id) {
            renderStudioGeneratedArtifact(artifact.artifact_id, artifact.files, "generate", imageResultNotice(artifact));
        } else {
            showStudioStatus("Generation returned no artifact.", "error");
        }
    } catch (e) {
        const model = selectedImageModel(el.studioModelSelect);
        applyImageCredentialWarning(e, model);
        if (model && model.provider_name === "vertex_ai" && (e.message || "").includes("submission outcome is unknown"))
            window.rookUnknownGoogleImageSubmission = true;
        showStudioStatus(imageErrorMessage(e), "error");
    } finally {
        setGenerating(el.studioGenerateBtn, el.studioGenerateText, el.studioGenerateSpinner, false);
    }
}

function showStudioImageJobStatus(status) {
    const state = status && status.state || "unknown";
    if (state === "queued") showStudioStatus("Image job queued...", "info");
    else if (state === "submitting") showStudioStatus("Submitting image job...", "info");
    else if (state === "polling") showStudioStatus("Image job running...", "info");
    else if (state === "reconnecting") showStudioStatus("Reconnecting to image job...", "info");
    else if (state === "materializing") showStudioStatus("Saving generated image...", "info");
    else if (state === "complete") showStudioStatus("Image job complete.", "success");
    else if (state === "cancelled") showStudioStatus("Image job cancelled.", "error");
    else if (state === "error") showStudioStatus("Image job failed.", "error");
    else showStudioStatus(`Image job ${state}...`, "info");
}

async function studioGenerateImageJob(args, model) {
    if (isSourceImageAsyncImageModel(model) && !isDirectBanana(model)) args.aspect_ratio = "match_input_image";
    const result = await awaitImageJobResult(args, showStudioImageJobStatus);
    if (result && result.result_artifact_id) {
        renderStudioGeneratedArtifact(result.result_artifact_id, result.files, "generate", imageResultNotice(result));
    } else {
        showStudioStatus("Generation returned no artifact.", "error");
    }
}

// ─── Gallery View ─────────────────────────────────────────────────

function isVideoArtifactKind(kind) {
    return kind === "generated_video" || kind === "imported_video";
}

function hasStudioSourceImage() {
    return !!(studioSource && (
        (studioSource.source === "artifact" && studioSource.artifact_id) ||
        studioSource.path));
}

function artifactImageRef(src) {
    return {
        kind: "artifact_id",
        artifact_id: src.artifact_id,
        role: src.role || "image",
    };
}

function applyStudioSourceArgs(args) {
    if (studioSource.source === "artifact" && studioSource.artifact_id) {
        Object.assign(args, { input_image: artifactImageRef(studioSource) });
    } else if (studioSource.path) {
        args.input_image_path = studioSource.path;
    }
}

function applyStudioReferenceArgs(args) {
    applyImageReferenceArgs(args, studioReferences);
}

function applyImageReferenceArgs(args, references) {
    const artifactRefs = references
        .filter(r => r && r.artifact_id)
        .map(artifactImageRef);
    const pathRefs = references
        .filter(r => r && r.path)
        .map(r => r.path);
    if (artifactRefs.length > 0 && pathRefs.length > 0) {
        throw new Error("Reference images must come from the same source type. Clear references and add them again.");
    }
    if (artifactRefs.length > 0) args.reference_images = artifactRefs;
    if (pathRefs.length > 0) args.reference_image_paths = pathRefs;
}

function attachThumbRetry(img, onExhausted = null, isStillCurrent = null) {
    if (!img) return;
    if (typeof img._rookRetryCleanup === "function") {
        img._rookRetryCleanup();
    }
    let retries = 0;
    let timerId = null;
    const rawSrc = (typeof img.getAttribute === "function" ? img.getAttribute("src") : null) || img.src || "";
    const baseSrc = rawSrc.replace(/([?&])r=\d+(?:&|$)/, (m, sep) => (sep === "?" ? "?" : "&")).replace(/[?&]$/, "");
    const cleanup = () => {
        if (timerId !== null) {
            clearTimeout(timerId);
            timerId = null;
        }
        img.removeEventListener("error", onError);
        if (img._rookRetryCleanup === cleanup) {
            delete img._rookRetryCleanup;
        }
    };
    const onError = () => {
        if (isStillCurrent && !isStillCurrent()) {
            cleanup();
            return;
        }
        if (!baseSrc.includes("thumb=") || retries >= 20 || img.isConnected === false) {
            cleanup();
            if (typeof onExhausted === "function") onExhausted();
            return;
        }
        retries++;
        const delayMs = Math.min(3000, Math.round(400 * Math.pow(1.4, Math.min(retries - 1, 8))));
        timerId = setTimeout(() => {
            timerId = null;
            if (img.isConnected === false || (isStillCurrent && !isStillCurrent())) {
                cleanup();
                return;
            }
            const sep = baseSrc.includes("?") ? "&" : "?";
            const nextUrl = `${baseSrc}${sep}r=${retries}`;
            if (typeof img.setAttribute === "function") {
                img.setAttribute("src", nextUrl);
            }
            img.src = nextUrl;
        }, delayMs);
    };
    img._rookRetryCleanup = cleanup;
    img.addEventListener("error", onError);
}

async function loadGallery() {
    el.galleryGrid.innerHTML = '<div class="gallery-empty"><span>Loading…</span></div>';
    try {
        // Gallery shows generated and imported media together. The
        // list_artifacts takes a single `kind` filter, so we issue the
        // calls in parallel and merge on the client. Sort: created_at
        // desc with artifact_id desc as the deterministic tie-breaker
        // (Codex sign-off note — equal-timestamp items must not jitter
        // between reloads).
        const [imgData, vidData, importedImageData, importedVideoData, preprocessedImageData, packageData] = await Promise.all([
            bridgeCall("list_artifacts", { kind: "generated_image", limit: 100 }),
            bridgeCall("list_artifacts", { kind: "generated_video", limit: 100 }),
            bridgeCall("list_artifacts", { kind: "imported_image", limit: 100 }),
            bridgeCall("list_artifacts", { kind: "imported_video", limit: 100 }),
            bridgeCall("list_artifacts", { kind: "preprocessed_image", limit: 100 }),
            bridgeCall("list_artifacts", { kind: "reconstruction_package", limit: 100 }).catch(() => ({ artifacts: [] })),
        ]);
        const pkgItems = (packageData && Array.isArray(packageData.artifacts)) ? packageData.artifacts : [];
        const getPkgField = (p, key) => (p && p[key]) || (p && p.metadata && p.metadata[key]) || "";
        const hasThumbBlob = (p) => Boolean(p && p.artifact_id && Array.isArray(p.files) && p.files.some(f => f.role === "thumbnail"));
        const isDerivedPkg = (p) => {
            if (!p || !p.artifact_id) return false;
            const parentId = getPkgField(p, "parent_package_id");
            if (parentId) return true;
            const rootId = getPkgField(p, "root_package_id");
            if (rootId && rootId !== p.artifact_id) return true;
            const op = getPkgField(p, "operation");
            return op === "convert" || op === "retopology";
        };
        const familyRootIdOf = (p) => getPkgField(p, "root_package_id") || getPkgField(p, "parent_package_id") || (p && p.artifact_id) || "";

        const pkgById = new Map();
        for (const p of pkgItems) {
            if (p && p.artifact_id) pkgById.set(p.artifact_id, p);
        }

        const resolvePrimaryFormat = (files) => {
            const list = Array.isArray(files) ? files : [];
            const roleOrder = [
                ["model_glb", "GLB"],
                ["model_fbx", "FBX"],
                ["model_obj", "OBJ"],
                ["model_stl", "STL"],
                ["model_usdz", "USDZ"],
            ];
            for (const [role, label] of roleOrder) {
                if (list.some(f => f.role === role)) return label;
            }
            return "";
        };

        const variantCountByRoot = new Map();
        const familyThumbByRoot = new Map();
        const galleryFamilyMap = new Map();
        const rootPkgItems = [];
        const orphanByRoot = new Map();

        for (const p of pkgItems) {
            if (!p || !p.artifact_id) continue;
            const rootId = familyRootIdOf(p);
            const entryJobId = getPkgField(p, "job_id");
            if (entryJobId) {
                let members = galleryFamilyMap.get(rootId);
                if (!members) {
                    members = [];
                    galleryFamilyMap.set(rootId, members);
                }
                members.push({
                    job_id: entryJobId,
                    result_artifact_id: p.artifact_id,
                    parent_package_id: getPkgField(p, "parent_package_id") || null,
                    root_package_id: rootId,
                    operation: getPkgField(p, "operation") || "",
                    topology: getPkgField(p, "topology") || "",
                    primary_format: resolvePrimaryFormat(p.files),
                    model_id: getPkgField(p, "model_id") || "",
                    result_kind: "reconstruction_package",
                    result_available: true,
                    state: "complete",
                });
            }
            const derived = isDerivedPkg(p);
            if (!derived) {
                rootPkgItems.push(p);
                if (hasThumbBlob(p)) {
                    familyThumbByRoot.set(rootId, p.artifact_id);
                }
            } else {
                variantCountByRoot.set(rootId, (variantCountByRoot.get(rootId) || 0) + 1);
                if (hasThumbBlob(p) && !familyThumbByRoot.has(rootId)) {
                    familyThumbByRoot.set(rootId, p.artifact_id);
                }
                const rootPkg = pkgById.get(rootId);
                if (!rootPkg || isDerivedPkg(rootPkg)) {
                    const existing = orphanByRoot.get(rootId);
                    if (!existing || (!hasThumbBlob(existing) && hasThumbBlob(p))) {
                        orphanByRoot.set(rootId, p);
                    }
                }
            }
        }

        const visiblePkgItems = [...rootPkgItems, ...orphanByRoot.values()];
        galleryItems = [
            ...(imgData.artifacts || []),
            ...(vidData.artifacts || []),
            ...(importedImageData.artifacts || []),
            ...(importedVideoData.artifacts || []),
            ...(preprocessedImageData.artifacts || []),
            ...visiblePkgItems,
        ].sort((a, b) => {
            const tA = a.created_at || "";
            const tB = b.created_at || "";
            const byTime = tB.localeCompare(tA);
            if (byTime !== 0) return byTime;
            const idA = a.artifact_id || "";
            const idB = b.artifact_id || "";
            return idB.localeCompare(idA);
        });

        if (galleryItems.length === 0) {
            el.galleryGrid.innerHTML = `
                <div class="gallery-empty">
                    <span>No media yet</span>
                    <p>Generate or import media to see it here</p>
                </div>`;
            return;
        }

        const resolvePackageFormatBadge = (item) => {
            const files = Array.isArray(item.files) ? item.files : [];
            const topo = getPkgField(item, "topology") === "quad" ? "Quad " : "";
            const roleOrder = [
                ["model_glb", "GLB"],
                ["model_fbx", "FBX"],
                ["model_obj", "OBJ"],
                ["model_stl", "STL"],
                ["model_usdz", "USDZ"],
            ];
            let baseLabel = "3D Package";
            for (const [role, label] of roleOrder) {
                if (files.some(f => f.role === role)) {
                    baseLabel = `3D · ${topo}${label}`;
                    break;
                }
            }
            const rootId = familyRootIdOf(item);
            const collapsedCount = isDerivedPkg(item)
                ? Math.max(0, (variantCountByRoot.get(rootId) || 1) - 1)
                : (variantCountByRoot.get(rootId) || 0);
            if (collapsedCount > 0) {
                return `${baseLabel} · +${collapsedCount} variant${collapsedCount === 1 ? "" : "s"}`;
            }
            return baseLabel;
        };

        el.galleryGrid.innerHTML = galleryItems.map(item => {
            const id = item.artifact_id;
            const approved = item.flags && item.flags.approved;
            const isPkg = item.kind === "reconstruction_package";
            const isVideo = isVideoArtifactKind(item.kind);
            const resolvedThumbPkgId = isPkg
                ? (familyThumbByRoot.get(familyRootIdOf(item)) || "")
                : "";
            const role = isPkg ? (resolvedThumbPkgId ? "thumbnail" : null) : pickDisplayRole(item);
            const thumbSourceId = isPkg ? resolvedThumbPkgId : id;
            const thumbUrl = (role && thumbSourceId)
                ? `/blob/${encodeURIComponent(thumbSourceId)}/${encodeURIComponent(role)}`
                : "";
            const boundedThumbUrl = thumbUrl ? `${thumbUrl}?thumb=512` : "";
            const posterRole = isVideo
                ? (item.files || []).find(f => f.role === "poster")?.role
                : null;
            const posterUrl = posterRole
                ? `/blob/${encodeURIComponent(id)}/${encodeURIComponent(posterRole)}?thumb=512`
                : "";
            let thumbMarkup;
            if (isVideo) {
                if (posterUrl) {
                    thumbMarkup = `<img src="${posterUrl}" loading="lazy" decoding="async" alt="Video poster">`;
                } else if (thumbUrl) {
                    thumbMarkup = `<video src="${thumbUrl}" muted preload="none"></video>`;
                } else {
                    thumbMarkup = '<div class="gallery-thumb-stub">no video</div>';
                }
            } else if (isPkg) {
                thumbMarkup = boundedThumbUrl
                    ? `<img src="${boundedThumbUrl}" loading="lazy" decoding="async" alt="3D model preview">`
                    : '<div class="gallery-thumb-stub">3D</div>';
            } else {
                thumbMarkup = boundedThumbUrl
                    ? `<img src="${boundedThumbUrl}" loading="lazy" decoding="async" alt="Artifact thumbnail">`
                    : '<div class="gallery-thumb-stub">no image</div>';
            }
            const pkgJobId = isPkg ? getPkgField(item, "job_id") : "";
            const pkgRootId = isPkg ? familyRootIdOf(item) : "";
            const jobIdAttr = pkgJobId ? `data-job-id="${escapeAttr(pkgJobId)}"` : "";
            const rootIdAttr = pkgRootId ? `data-root-id="${escapeAttr(pkgRootId)}"` : "";
            const kindLabel = isPkg ? resolvePackageFormatBadge(item) : (item.kind || "");
            return `
                <div class="gallery-item ${approved ? "is-approved" : ""} ${isVideo ? "gallery-item-video" : ""} ${isPkg ? "gallery-item-3d" : ""}" data-id="${escapeAttr(id)}" data-kind="${escapeAttr(item.kind || "")}" ${jobIdAttr} ${rootIdAttr}>
                    <div class="gallery-thumb-wrap">
                        ${thumbMarkup}
                        ${isVideo ? '<div class="gallery-kind-badge">VIDEO</div>' : ""}
                        ${isPkg ? '<div class="gallery-kind-badge">3D</div>' : ""}
                        ${approved ? '<div class="gallery-type-badge">APPROVED</div>' : ""}
                    </div>
                    <div class="gallery-item-info">
                        <p>${escapeHtml(formatTimestamp(item.created_at))}</p>
                        <p>${escapeHtml(kindLabel)}</p>
                    </div>
                </div>
            `;
        }).join("");

        el.galleryGrid.querySelectorAll(".gallery-item").forEach(item => {
            item.addEventListener("click", () => {
                if (item.dataset.kind === "reconstruction_package"
                    && typeof Reconstruct !== "undefined"
                    && Reconstruct
                    && typeof Reconstruct.openPackageFromGallery === "function") {
                    const familyKey = item.dataset.rootId || item.dataset.id;
                    const familyEntries = galleryFamilyMap.get(familyKey) || null;
                    Reconstruct.openPackageFromGallery(item.dataset.id, item.dataset.jobId || null, familyEntries);
                    return;
                }
                openArtifactModal(item.dataset.id);
            });
        });
        el.galleryGrid.querySelectorAll(".gallery-thumb-wrap img")?.forEach(img => {
            attachThumbRetry(img);
        });
    } catch (e) {
        el.galleryGrid.innerHTML = `<div class="gallery-empty"><span>Error: ${escapeHtml(e.message)}</span></div>`;
    }
}

async function openArtifactsFolder() {
    try {
        await bridgeCall("open_artifacts_folder", {});
    } catch (e) {
        window.alert(`Could not open artifacts folder: ${e.message}`);
    }
}

async function startMediaImport() {
    if (isStartingMediaImport) return;
    isStartingMediaImport = true;
    if (el.addMediaGalleryBtn) el.addMediaGalleryBtn.disabled = true;
    try {
        const job = await bridgeCall("start_media_import", {});
        if (job && job.created === false && job.reason === "empty_selection") {
            return;
        }
        if (!job || job.created !== true || !job.job_id) {
            window.alert("Media import did not create a job.");
            return;
        }
        rememberMediaImportJob(job);
        renderMediaImportJobs();
        if (job.state === "complete") {
            if (currentView === "gallery") loadGallery();
        } else {
            pollMediaImportJob(job.job_id);
        }
    } catch (e) {
        window.alert(`Could not start media import: ${errorToText(e)}`);
    } finally {
        isStartingMediaImport = false;
        if (el.addMediaGalleryBtn) el.addMediaGalleryBtn.disabled = false;
    }
}

async function loadMediaImportJobs() {
    if (!el.mediaImportList) return;
    try {
        const data = await bridgeCall("list_media_import_jobs", {});
        mediaImportJobs = new Map();
        for (const job of (data.jobs || [])) {
            rememberMediaImportJob(job);
        }
        renderMediaImportJobs();
        for (const job of mediaImportJobs.values()) {
            if (job.state !== "complete") pollMediaImportJob(job.job_id);
        }
    } catch (e) {
        el.mediaImportPanel?.classList.remove("hidden");
        el.mediaImportList.innerHTML =
            `<div class="media-import-empty">Could not load media imports: ${escapeHtml(errorToText(e))}</div>`;
    }
}

function rememberMediaImportJob(job) {
    if (!job || !job.job_id) return null;
    mediaImportJobs.set(job.job_id, job);
    return job;
}

function renderMediaImportJobs() {
    if (!el.mediaImportPanel || !el.mediaImportList) return;
    const jobs = [...mediaImportJobs.values()]
        .sort((a, b) => (b.updated_at || b.created_at || "").localeCompare(a.updated_at || a.created_at || ""));

    if (jobs.length === 0) {
        el.mediaImportPanel.classList.add("hidden");
        el.mediaImportList.innerHTML = "";
        return;
    }

    el.mediaImportPanel.classList.remove("hidden");
    const rows = [];
    for (const job of jobs) {
        for (const file of (job.files || [])) {
            const message = file.message || file.failure_code || "";
            const openButton = file.artifact_id
                ? `<button class="btn btn-secondary media-import-open" data-id="${escapeAttr(file.artifact_id)}">Open</button>`
                : "";
            rows.push(`
                <div class="media-import-row state-${escapeAttr(file.status || job.state || "")}">
                    <div class="media-import-main">
                        <span class="media-import-name">${escapeHtml(file.basename || "media")}</span>
                        <span class="media-import-status">${escapeHtml(file.status || job.state || "")}</span>
                        ${message ? `<span class="media-import-message" title="${escapeAttr(message)}">${escapeHtml(message)}</span>` : ""}
                    </div>
                    <div class="media-import-actions">${openButton}</div>
                </div>`);
        }
    }

    el.mediaImportList.innerHTML = rows.length
        ? rows.join("")
        : '<div class="media-import-empty">No files in recent import jobs.</div>';

    el.mediaImportList.querySelectorAll(".media-import-open").forEach(btn => {
        btn.addEventListener("click", async () => {
            switchView("gallery");
            await loadGallery();
            openArtifactModal(btn.dataset.id);
        });
    });
}

async function awaitMediaImportJob(jobId) {
    const maxAttempts = 150;
    const reservedPollerSlot = jobId && !mediaImportPollers.has(jobId);
    if (reservedPollerSlot) mediaImportPollers.set(jobId, null);
    try {
        for (let attempt = 0; attempt < maxAttempts; attempt++) {
            const job = await bridgeCall("get_media_import_job", { job_id: jobId });
            rememberMediaImportJob(job);
            renderMediaImportJobs();
            if (job && job.state === "complete") return job;
            await delay(1200);
        }
    } finally {
        if (reservedPollerSlot) mediaImportPollers.delete(jobId);
    }
    throw new Error("Media import did not finish within 3 minutes.");
}

function pollMediaImportJob(jobId) {
    if (!jobId || mediaImportPollers.has(jobId)) return;
    const current = mediaImportJobs.get(jobId);
    if (current && current.state === "complete") return;
    const tick = async () => {
        try {
            const previous = mediaImportJobs.get(jobId);
            const previousArtifacts = new Set(
                ((previous && previous.files) || [])
                    .map(file => file.artifact_id)
                    .filter(Boolean));
            const job = await bridgeCall("get_media_import_job", { job_id: jobId });
            rememberMediaImportJob(job);
            renderMediaImportJobs();

            const currentArtifacts = ((job && job.files) || [])
                .map(file => file.artifact_id)
                .filter(Boolean);
            const hasNewArtifact = currentArtifacts.some(id => !previousArtifacts.has(id));
            if (hasNewArtifact && currentView === "gallery") {
                loadGallery();
            }

            if (job && job.state === "complete") {
                mediaImportPollers.delete(jobId);
                if (currentView === "gallery") loadGallery();
                return;
            }
        } catch (e) {
            mediaImportPollers.delete(jobId);
            if (el.mediaImportPanel && el.mediaImportList) {
                el.mediaImportPanel.classList.remove("hidden");
                el.mediaImportList.insertAdjacentHTML(
                    "afterbegin",
                    `<div class="media-import-empty">Import poll failed: ${escapeHtml(errorToText(e))}</div>`);
            }
            return;
        }

        const timeoutId = setTimeout(tick, 1200);
        mediaImportPollers.set(jobId, timeoutId);
    };

    const timeoutId = setTimeout(tick, 0);
    mediaImportPollers.set(jobId, timeoutId);
}

function pickDisplayRole(summary) {
    // Gallery summary embeds the `files[]` list. PR-V3: pick the
    // playback-or-image role appropriate to the artifact kind.
    if (!summary || !Array.isArray(summary.files)) return null;
    const isVideo = isVideoArtifactKind(summary.kind);
    const preferred = isVideo
        ? ["video", "primary", "media"]
        : ["image", "thumbnail", "preview"];
    for (const role of preferred) {
        if (summary.files.some(f => f.role === role)) return role;
    }
    // Fall back to the first file whose extension matches the kind.
    const re = isVideo
        ? /\.(mp4|webm|mov)$/i
        : /\.(png|jpe?g|webp|gif|bmp)$/i;
    for (const f of summary.files) {
        if (re.test(f.path || "")) return f.role;
    }
    return null;
}

async function openArtifactModal(id) {
    try {
        modalArtifact = await bridgeCall("get_artifact", { artifact_id: id });
    } catch (e) {
        showStatus(e.message, "error");
        return;
    }
    modalDisplayRole = pickDisplayRole(modalArtifact);
    const src = modalDisplayRole
        ? `/blob/${encodeURIComponent(id)}/${encodeURIComponent(modalDisplayRole)}?ts=${Date.now()}`
        : "";

    // PR-V3: kind-aware render. Image artifacts use <img>; video
    // artifacts use <video controls>. Both elements live in the modal
    // markup; we toggle the inactive one.
    const isVideo = isVideoArtifactKind(modalArtifact.kind);
    const modalSwitcher = el.modalLayerSwitcher || document.getElementById("modal-layer-switcher");
    if (isVideo) {
        if (modalSwitcher) {
            if (typeof modalSwitcher.replaceChildren === "function") modalSwitcher.replaceChildren();
            modalSwitcher.classList?.add?.("hidden");
        }
        el.modalImage.classList.add("hidden");
        el.modalImage.classList?.remove("is-checkerboard");
        el.modalImage.src = "";
        if (el.modalVideo) {
            el.modalVideo.classList.remove("hidden");
            el.modalVideo.src = src;
            // Try to autoplay muted as a preview affordance — controls
            // remain available so the user can pause / unmute.
            try { el.modalVideo.load(); } catch { /* ignore */ }
        }
    } else {
        if (el.modalVideo) {
            el.modalVideo.pause?.();
            el.modalVideo.removeAttribute("src");
            el.modalVideo.load?.();
            el.modalVideo.classList.add("hidden");
        }
        el.modalImage.classList.remove("hidden");
        renderLayerPreview({
            switcherEl: modalSwitcher,
            imgEl: el.modalImage,
            containerEl: el.modalImage,
            artifactId: id,
            files: modalArtifact.files,
            initialRole: modalDisplayRole || "image",
            onSelectRole: role => { modalDisplayRole = role; },
        });
    }

    el.modalPrompt.textContent =
        (modalArtifact.metadata && (
            modalArtifact.metadata.prompt
            || modalArtifact.metadata.configured_fal_execution?.effective_request?.prompt
        )) || "";
    const model = (modalArtifact.metadata && modalArtifact.metadata.model) || "";
    const when = formatTimestamp(modalArtifact.created_at);
    el.modalMeta.textContent = [modalArtifact.kind, model, when].filter(Boolean).join(" · ");
    el.modalApproveBtn.disabled = false;
    el.modalDeleteBtn.disabled = false;
    const canReconstruct = canReconstructArtifact(modalArtifact);
    el.modalReconstructBtn?.classList.toggle("hidden", !canReconstruct);
    if (el.modalReconstructBtn) el.modalReconstructBtn.disabled = false;
    el.modal.classList.remove("hidden");
}

function closeModal() {
    el.modal.classList.add("hidden");
    el.modalImage.src = "";
    if (el.modalVideo) {
        el.modalVideo.pause?.();
        el.modalVideo.removeAttribute("src");
        el.modalVideo.load?.();
        el.modalVideo.classList.add("hidden");
    }
    modalArtifact = null;
    modalDisplayRole = null;
}

async function approveCurrentArtifact(id) {
    if (!id) return;
    try {
        await bridgeCall("approve_artifact", { artifact_id: id });
        showStatus("Artifact approved.", "success");
        if (currentView === "gallery") loadGallery();
    } catch (e) {
        showStatus(e.message, "error");
    }
}

async function revealCurrentArtifact() {
    if (!modalArtifact || !modalDisplayRole) return;
    try {
        await bridgeCall("reveal_artifact_file", {
            artifact_id: modalArtifact.artifact_id,
            role: modalDisplayRole,
        });
    } catch (e) {
        showStatus(e.message, "error");
    }
}

function canReconstructArtifact(artifact) {
    return !!artifact
        && (artifact.kind === "generated_image"
            || artifact.kind === "imported_image"
            || artifact.kind === "captured_viewport"
            || artifact.kind === "preprocessed_image")
        && Array.isArray(artifact.files)
        && artifact.files.some(f => f.role === "image");
}

async function deleteCurrentArtifact(id) {
    if (!id) return;
    if (!window.confirm("Delete this artifact? This cannot be undone.")) return;
    try {
        await bridgeCall("delete_artifact", { artifact_id: id });
        closeModal();
        if (currentView === "gallery") loadGallery();
    } catch (e) {
        showStatus(e.message, "error");
    }
}

// ─── Settings View ────────────────────────────────────────────────

async function loadSettingsOverview() {
    try {
        const data = await bridgeCall("get_settings_overview");
        mediaProviderPreference = data.media_provider || "auto";
        const preferred = document.getElementById("media-provider");
        if (preferred) preferred.value = mediaProviderPreference;
        const formatCount = value =>
            (typeof value === "number") ? String(value) : "—";
        // Show the friendly label in the Settings overview, falling
        // back to the short name if the catalog is missing the match.
        const defaultEntry = Array.isArray(data.available_models)
            ? data.available_models.find(m => m.short_name === data.default_model)
            : null;
        el.overviewDefaultModel.textContent =
            (defaultEntry && defaultEntry.label) || data.default_model || "—";
        const artifactCounts = data.artifact_counts_by_kind || {};
        el.overviewGeneratedImageCount.textContent = formatCount(artifactCounts.generated_image);
        el.overviewCapturedViewportCount.textContent = formatCount(artifactCounts.captured_viewport);
        el.overviewEnhancedPromptCount.textContent = formatCount(artifactCounts.enhanced_prompt);
        el.overviewDepthMapCount.textContent = formatCount(artifactCounts.depth_map);
        el.overviewArtifactCount.textContent = formatCount(data.artifact_count);
        el.overviewKeyStatus.textContent = data.has_api_key ? "Configured" : "Not configured";
        rememberProviderSecretKeys(data.provider_credentials);
        renderProviderCredentials(data.provider_credentials);
        if (el.apiKey && el.apiKeyStatus && data.has_api_key) {
            // Show the truncated preview in the input placeholder so
            // it's visibly clear the key persists across sessions —
            // matches SA_Banana's "AIza…xyz1" affordance. The input
            // value stays empty; re-saving is only needed to replace.
            const preview = data.api_key_preview || "API key configured";
            el.apiKey.placeholder = preview;
            el.apiKeyStatus.textContent = `API key configured (${preview}).`;
            el.apiKeyStatus.className = "status-indicator success";
        } else if (el.apiKey && el.apiKeyStatus) {
            el.apiKey.placeholder = "Enter your API key";
            el.apiKeyStatus.textContent = "No API key configured.";
            el.apiKeyStatus.className = "status-indicator error";
        }

        await Video.refreshAvailability();
        const loadedImageModels = await loadImageModels();
        if (!loadedImageModels) {
            // Populate model dropdowns from the legacy server-side alias
            // when the canonical image catalog op is absent or fails. If
            // `available_models` is absent (e.g. an older companion),
            // leave the HTML-embedded defaults in place rather than
            // wiping them — that mistake was PR-7b's original "only one
            // option" bug.
            if (Array.isArray(data.available_models) && data.available_models.length > 0) {
                modelCatalog = data.available_models.map(normalizeLegacyAvailableModel);
                populateImageModelDropdowns(modelCatalog);
                if (data.default_model) {
                    restoreSelectValueIfSelectable(el.modelSelect, data.default_model);
                    if (el.studioModelSelect) el.studioModelSelect.value = data.default_model;
                    syncResolutionOptions();
                }
            } else if (data.default_model) {
                // Server returned no catalog but did give a default —
                // select that option in the existing dropdown if it's
                // there, else leave the HTML defaults alone.
                const pickDefault = (sel) => {
                    if (!sel) return;
                    for (const opt of sel.options) {
                        if (opt.value === data.default_model) {
                            sel.value = data.default_model;
                            break;
                        }
                    }
                };
                pickDefault(el.modelSelect);
                pickDefault(el.studioModelSelect);
                syncResolutionOptions();
            }
        }

        if (modelCatalog.length === 0) {
            const allowed = data.allowed_resolutions || ["1K", "2K", "4K"];
            populateResolutionSelect(el.resolutionSelect, allowed);
            populateResolutionSelect(el.studioResolutionSelect, allowed);
        }
    } catch (e) {
        if (el.apiKeyStatus) {
            el.apiKeyStatus.textContent = e.message;
            el.apiKeyStatus.className = "status-indicator error";
        }
    }
}

async function saveApiKey() {
    if (!el.apiKey || !el.apiKeyStatus || !el.saveApiKeyBtn) return;
    const key = el.apiKey.value.trim();
    if (!key) {
        el.apiKeyStatus.textContent = "Enter a key first.";
        el.apiKeyStatus.className = "status-indicator error";
        return;
    }
    el.saveApiKeyBtn.disabled = true;
    el.apiKeyStatus.textContent = "Saving...";
    el.apiKeyStatus.className = "status-indicator";
    try {
        const data = await bridgeCall("set_api_key", { api_key: key });
        el.apiKey.value = "";
        el.apiKey.placeholder = data.api_key_preview || "API key configured";
        el.apiKeyStatus.textContent = "Saved.";
        el.apiKeyStatus.className = "status-indicator success";
        loadSettingsOverview();
    } catch (e) {
        el.apiKeyStatus.textContent = e.message;
        el.apiKeyStatus.className = "status-indicator error";
    } finally {
        el.saveApiKeyBtn.disabled = false;
    }
}

async function testApiKey() {
    if (!el.apiKey || !el.apiKeyStatus || !el.testApiKeyBtn) return;
    const inline = el.apiKey.value.trim();
    el.testApiKeyBtn.disabled = true;
    el.apiKeyStatus.textContent = "Testing...";
    el.apiKeyStatus.className = "status-indicator";
    try {
        const args = {};
        if (inline) args.api_key = inline;
        await bridgeCall("test_api_key", args);
        el.apiKeyStatus.textContent = "Test passed.";
        el.apiKeyStatus.className = "status-indicator success";
    } catch (e) {
        el.apiKeyStatus.textContent = e.message;
        el.apiKeyStatus.className = "status-indicator error";
    } finally {
        el.testApiKeyBtn.disabled = false;
    }
}

function secretOverlayKey(providerName, secretKey) {
    return `${providerName}::${secretKey}`;
}

function clearSecretOverlay(providerName, secretKey) {
    sessionValidationBySecret.delete(secretOverlayKey(providerName, secretKey));
}

function providerDisplayName(name) {
    if (name === "gemini" || name === "veo") return "Google AI Studio";
    if (name === "vertex_ai") return "Vertex AI";
    if (name === "fal") return "fal.ai";
    if (name === "tripo") return "Tripo 3D";
    return name || "Provider";
}

function providerHelpText(name) {
    if (name === "gemini") {
        return "Get your key from Google AI Studio. Stored encrypted under your Windows profile. Nano Banana 2, Pro and Omni can use fal.ai automatically if a Google key is missing or rejected. Nano Banana 3 requires a confirmed fal quote.";
    }
    if (name === "fal") {
        return "Get your key from fal.ai. Settings tests avoid generation work by default.";
    }
    if (name === "tripo") {
        return "Get your key from platform.tripo3d.ai. Tested against GET /v3/account/balance without spending credits.";
    }
    return "Stored encrypted under your Windows profile.";
}

function credentialStatusClass(validation) {
    if (validation === "valid") return "success";
    if (validation === "invalid") return "error";
    if (validation === "inconclusive") return "warning";
    return "";
}

function credentialStatusText(secret, validation) {
    if (validation === "valid") return "Credential test passed.";
    if (validation === "invalid") return secret.message || "Credential test failed.";
    if (validation === "inconclusive") return secret.message || "Credential test was inconclusive.";
    if (secret.presence === "present") {
        return secret.preview ? `Configured (${secret.preview}).` : "Configured.";
    }
    return "Not configured.";
}

function renderProviderCredentials(providers) {
    if (!el.providerCredentials) return;
    const list = Array.isArray(providers) ? providers : [];
    if (list.length === 0) {
        el.providerCredentials.innerHTML = `<p class="provider-credential-empty">No provider credentials are configured for this build.</p>`;
        return;
    }

    el.providerCredentials.innerHTML = list.map(provider => {
        const providerName = provider.provider_name || "";
        const providerAvailability = provider.availability || "";
        const secrets = Array.isArray(provider.secrets) ? provider.secrets : [];
        const fields = secrets.map(secret => {
            const key = secret.key || "";
            const overlay = sessionValidationBySecret.get(secretOverlayKey(providerName, key));
            const validation = overlay || secret.validation_state || "not_attempted";
            const preview = secret.preview || "";
            const placeholder = preview || `Enter ${secret.display_name || "credential"}`;
            return `
                <div class="provider-secret" data-provider="${escapeAttr(providerName)}" data-secret-key="${escapeAttr(key)}">
                    <label>${escapeHtml(secret.display_name || key)}</label>
                    <div class="input-group">
                        <input type="password" class="provider-secret-input" placeholder="${escapeAttr(placeholder)}">
                    </div>
                    <span class="input-hint">${escapeHtml(providerHelpText(providerName))}</span>
                    <div class="settings-actions">
                        <button class="btn btn-secondary provider-secret-test" type="button">Test</button>
                        <button class="btn btn-primary provider-secret-save" type="button">Save Key</button>
                        <button class="btn btn-secondary provider-secret-clear" type="button">Clear</button>
                    </div>
                    <div class="status-indicator provider-secret-status ${credentialStatusClass(validation)}">${escapeHtml(credentialStatusText(secret, validation))}</div>
                </div>`;
        }).join("");
        return `
            <section class="provider-credential-card" data-provider="${escapeAttr(providerName)}">
                <div class="provider-credential-header">
                    <h4>${escapeHtml(providerDisplayName(providerName))}</h4>
                    <span>${escapeHtml(providerAvailability.replace(/_/g, " "))}</span>
                </div>
                ${fields}
            </section>`;
    }).join("");
}

function providerSecretContext(target) {
    const row = target.closest(".provider-secret");
    if (!row) return null;
    return {
        row,
        providerName: row.dataset.provider || "",
        secretKey: row.dataset.secretKey || "",
        input: row.querySelector(".provider-secret-input"),
        status: row.querySelector(".status-indicator"),
    };
}

function handleProviderCredentialInput(e) {
    if (!e.target.classList.contains("provider-secret-input")) return;
    const ctx = providerSecretContext(e.target);
    if (!ctx) return;
    clearSecretOverlay(ctx.providerName, ctx.secretKey);
    populateImageModelDropdowns(modelCatalog);
    if (ctx.input.value.length > 0) {
        setProviderSecretStatus(ctx, "Unsaved edits.", "warning");
    }
}

function handleProviderCredentialClick(e) {
    const button = e.target.closest("button");
    if (!button) return;
    const ctx = providerSecretContext(button);
    if (!ctx) return;

    if (button.classList.contains("provider-secret-save")) {
        saveProviderSecret(ctx);
    } else if (button.classList.contains("provider-secret-test")) {
        testProviderSecret(ctx);
    } else if (button.classList.contains("provider-secret-clear")) {
        clearProviderSecret(ctx);
    }
}

function setProviderSecretStatus(ctx, message, type) {
    if (!ctx || !ctx.status) return;
    ctx.status.textContent = message;
    ctx.status.className = `status-indicator provider-secret-status ${type || ""}`.trim();
}

async function saveProviderSecret(ctx) {
    if (!ctx || !ctx.input) return;
    const value = ctx.input.value.trim();
    if (!value) {
        setProviderSecretStatus(ctx, "Enter a key first.", "error");
        return;
    }
    const saveBtn = ctx.row.querySelector(".provider-secret-save");
    if (saveBtn) saveBtn.disabled = true;
    setProviderSecretStatus(ctx, "Saving...", "");
    try {
        await bridgeCall("set_provider_secret", {
            provider_name: ctx.providerName,
            secret_key: ctx.secretKey,
            value,
        });
        clearSecretOverlay(ctx.providerName, ctx.secretKey);
        ctx.input.value = "";
        setProviderSecretStatus(ctx, "Saved.", "success");
        loadSettingsOverview();
    } catch (e) {
        setProviderSecretStatus(ctx, e.message, "error");
    } finally {
        if (saveBtn) saveBtn.disabled = false;
    }
}

async function testProviderSecret(ctx) {
    if (!ctx || !ctx.input) return;
    const testBtn = ctx.row.querySelector(".provider-secret-test");
    if (testBtn) testBtn.disabled = true;
    setProviderSecretStatus(ctx, "Testing...", "");
    try {
        const args = {
            provider_name: ctx.providerName,
            secret_key: ctx.secretKey,
        };
        const rawValue = ctx.input.value;
        const value = rawValue.trim();
        if (rawValue.length > 0) args.candidate_value = value;
        const data = await bridgeCall("test_provider_secret", args);
        const validation = data.validation_state || "inconclusive";
        sessionValidationBySecret.set(secretOverlayKey(ctx.providerName, ctx.secretKey), validation);
        populateImageModelDropdowns(modelCatalog);
        setProviderSecretStatus(
            ctx,
            data.message || credentialStatusText({ presence: "present" }, validation),
            credentialStatusClass(validation));
    } catch (e) {
        setProviderSecretStatus(ctx, e.message, "error");
    } finally {
        if (testBtn) testBtn.disabled = false;
    }
}

async function clearProviderSecret(ctx) {
    if (!ctx) return;
    const clearBtn = ctx.row.querySelector(".provider-secret-clear");
    if (clearBtn) clearBtn.disabled = true;
    setProviderSecretStatus(ctx, "Clearing...", "");
    try {
        await bridgeCall("clear_provider_secret", {
            provider_name: ctx.providerName,
            secret_key: ctx.secretKey,
        });
        clearSecretOverlay(ctx.providerName, ctx.secretKey);
        if (ctx.input) ctx.input.value = "";
        setProviderSecretStatus(ctx, "Cleared.", "success");
        loadSettingsOverview();
    } catch (e) {
        setProviderSecretStatus(ctx, e.message, "error");
    } finally {
        if (clearBtn) clearBtn.disabled = false;
    }
}

// ─── UI helpers ───────────────────────────────────────────────────

function showStatus(message, type) {
    el.statusMessage.textContent = message;
    el.statusMessage.className = `status-message ${type || "info"}`;
    el.statusMessage.classList.remove("hidden");
}
function hideStatus() { el.statusMessage.classList.add("hidden"); }

function showStudioStatus(message, type) {
    el.studioStatusMessage.textContent = message;
    el.studioStatusMessage.className = `status-message ${type || "info"}`;
    el.studioStatusMessage.classList.remove("hidden");
}
function hideStudioStatus() { el.studioStatusMessage.classList.add("hidden"); }

function setEnhancing(btn, textEl, spinnerEl, busy) {
    btn.disabled = busy;
    textEl.classList.toggle("hidden", busy);
    spinnerEl.classList.toggle("hidden", !busy);
}
function setGenerating(btn, textEl, spinnerEl, busy) {
    btn.disabled = busy;
    textEl.classList.toggle("hidden", busy);
    spinnerEl.classList.toggle("hidden", !busy);
}

function escapeHtml(s) {
    return String(s == null ? "" : s)
        .replace(/&/g, "&amp;")
        .replace(/</g, "&lt;")
        .replace(/>/g, "&gt;")
        .replace(/"/g, "&quot;")
        .replace(/'/g, "&#39;");
}
function escapeAttr(s) { return escapeHtml(s); }

function formatTimestamp(iso) {
    if (!iso) return "";
    try { return new Date(iso).toLocaleString(); }
    catch { return iso; }
}

// ─── Init ─────────────────────────────────────────────────────────

function init() {
    // Cache all DOM refs once the document is ready.
    el.navBtns = $$(".nav-btn");
    el.views = $$(".view");

    // Generate
    el.viewportSelect = $("viewport-select");
    el.previewContainer = document.querySelector(".preview-container");
    el.previewImage = $("preview-image");
    el.previewPlaceholder = $("preview-placeholder");
    el.captureBtn = $("capture-btn");
    el.prompt = $("prompt");
    el.modelSelect = $("model-select");
    el.resolutionSelect = $("resolution-select");
    el.aspectSelect = $("aspect-select");
    el.generateBtn = $("generate-btn");
    el.generateText = $("generate-text");
    el.generateSpinner = $("generate-spinner");
    el.statusMessage = $("status-message");
    el.resultPanel = $("result-panel");
    el.resultImageContainer = $("result-image-container");
    el.resultLayerSwitcher = $("result-layer-switcher");
    el.resultImage = $("result-image");
    el.approveBtn = $("approve-btn");
    el.revealResultBtn = $("reveal-result-btn");
    el.newBtn = $("new-btn");
    el.enhanceBtn = $("enhance-btn");
    el.enhanceText = $("enhance-text");
    el.enhanceSpinner = $("enhance-spinner");
    el.enhanceHint = $("enhance-hint");
    el.promptJsonPreview = $("prompt-json-preview");
    el.editPromptBtn = $("edit-prompt-btn");
    el.viewportDimsCaption = $("viewport-dims-caption");
    el.referencePreview = $("reference-preview");
    el.addReferenceBtn = $("add-reference-btn");
    el.clearReferencesBtn = $("clear-references");

    // Studio
    el.studioSourceContainer = document.querySelector(".source-preview-container");
    el.studioSourceImage = $("studio-source-image");
    el.studioSourcePlaceholder = $("studio-source-placeholder");
    el.studioSourceLabel = $("studio-source-label");
    el.studioUploadBtn = $("studio-upload-btn");
    el.studioCaptureDepthBtn = $("studio-capture-depth-btn");
    el.studioClearSourceBtn = $("studio-clear-source");
    el.studioPrompt = $("studio-prompt");
    el.studioEnhanceBtn = $("studio-enhance-btn");
    el.studioEnhanceText = $("studio-enhance-text");
    el.studioEnhanceSpinner = $("studio-enhance-spinner");
    el.studioEnhanceHint = $("studio-enhance-hint");
    el.studioReferencePreview = $("studio-reference-preview");
    el.studioAddReferenceBtn = $("studio-add-reference-btn");
    el.studioClearReferencesBtn = $("studio-clear-references");
    el.studioModelSelect = $("studio-model-select");
    el.studioResolutionSelect = $("studio-resolution-select");
    el.studioAspectSelect = $("studio-aspect-select");
    el.studioGenerateBtn = $("studio-generate-btn");
    el.studioGenerateText = $("studio-generate-text");
    el.studioGenerateSpinner = $("studio-generate-spinner");
    el.studioStatusMessage = $("studio-status-message");
    el.studioResultPanel = $("studio-result-panel");
    el.studioResultImageContainer = $("studio-result-image-container");
    el.studioLayerSwitcher = $("studio-layer-switcher");
    el.studioResultImage = $("studio-result-image");
    el.studioApproveBtn = $("studio-approve-btn");
    el.studioRevealResultBtn = $("studio-reveal-result-btn");
    el.studioNewBtn = $("studio-new-btn");
    el.studioPickGalleryBtn = $("studio-pick-gallery-btn");
    el.studioPickerModal = $("studio-picker-modal");
    el.studioPickerGrid = $("studio-picker-grid");
    el.studioPickerClose = $("studio-picker-close");
    el.studioResultTitle = $("studio-result-title");
    el.studioResultGenActions = $("studio-result-gen-actions");
    el.studioResultOpActions = $("studio-result-op-actions");
    el.studioUseAsSourceBtn = $("studio-use-as-source-btn");
    el.studioOpenInGalleryBtn = $("studio-open-in-gallery-btn");
    el.studioSendToReconstructBtn = $("studio-send-to-reconstruct-btn");
    el.studioOperations = $("studio-operations");
    el.studioRemoveBgBtn = $("studio-remove-bg-btn");
    el.studioOperationStatus = $("studio-operation-status");

    // Gallery
    el.galleryGrid = $("gallery-grid");
    el.refreshGalleryBtn = $("refresh-gallery");
    el.addMediaGalleryBtn = $("add-media-gallery");
    el.mediaImportPanel = $("media-import-panel");
    el.mediaImportList = $("media-import-list");
    el.refreshMediaImportsBtn = $("refresh-media-imports");
    el.openArtifactsFolderBtn = $("open-artifacts-folder");

    // Settings
    el.apiKey = $("api-key");
    el.toggleKeyBtn = $("toggle-key");
    el.saveApiKeyBtn = $("save-api-key");
    el.testApiKeyBtn = $("test-api-key");
    el.apiKeyStatus = $("api-key-status");
    el.providerCredentials = $("provider-credentials");
    el.overviewDefaultModel = $("overview-default-model");
    el.overviewGeneratedImageCount = $("overview-generated-image-count");
    el.overviewCapturedViewportCount = $("overview-captured-viewport-count");
    el.overviewEnhancedPromptCount = $("overview-enhanced-prompt-count");
    el.overviewDepthMapCount = $("overview-depth-map-count");
    el.overviewArtifactCount = $("overview-artifact-count");
    el.overviewKeyStatus = $("overview-key-status");

    // Modal
    el.modal = $("image-modal");
    el.modalImage = $("modal-image");
    el.modalVideo = $("modal-video"); // PR-V3 — kind-aware playback
    el.modalLayerSwitcher = $("modal-layer-switcher");
    el.modalPrompt = $("modal-prompt");
    el.modalMeta = $("modal-meta");
    el.modalApproveBtn = $("modal-approve-btn");
    el.modalReconstructBtn = $("modal-reconstruct-btn");
    el.modalRevealBtn = $("modal-reveal-btn");
    el.modalDeleteBtn = $("modal-delete-btn");
    // PR-V3: scope by the modal container — three modals now have a
    // .modal-close button (image artifact, video cost, video picker)
    // and the global selector returns whichever sits first in DOM
    // order. Each modal owns its own close.
    el.modalClose = el.modal.querySelector(".modal-close");

    // Video view (PR-V3)
    Video.cacheEls();
    Reconstruct.cacheEls();

    // ── Wire events ────────────────────────────────────────────

    el.navBtns.forEach(btn => btn.addEventListener("click", () => switchView(btn.dataset.view)));

    el.captureBtn.addEventListener("click", captureViewport);
    el.viewportSelect.addEventListener("change", captureViewport);
    el.previewImage.addEventListener("load", () => {
        // Generate preview box stays fixed; the captured bitmap uses
        // `object-fit: contain` so the full viewport letterboxes inside
        // the existing frame instead of resizing the surrounding layout.
        updateViewportDimsCaption();
    });
    el.previewImage.addEventListener("error", () => {
        if (el.viewportDimsCaption) el.viewportDimsCaption.classList.add("hidden");
        showStatus("Preview image failed to load.", "error");
    });
    // Aspect dropdown drives the RESULT panel's output shape at generate
    // time; it no longer reshapes the source preview. No change listener
    // needed on this view — the value is read in `generateImage`.
    document.getElementById("media-provider")?.addEventListener("change", async e => {
        const status = document.getElementById("media-provider-status");
        const select = e.target;
        select.disabled = true;
        try {
            await bridgeCall("set_media_provider", {provider: select.value});
            status.textContent = "Preference saved. Existing selections are unchanged.";
            await loadSettingsOverview();
        } catch (err) {
            select.value = mediaProviderPreference;
            status.textContent = err.message;
        } finally { select.disabled = false; }
    });
    el.modelSelect.addEventListener("change", () => {
        syncConfiguredImageForms();
        syncResolutionOptions();
        updateGenerateInputMode();
    });
    el.enhanceBtn.addEventListener("click", enhancePrompt);
    if (el.editPromptBtn) {
        el.editPromptBtn.addEventListener("click", () => {
            showPromptAsTextarea();
            el.prompt.focus();
        });
    }
    el.generateBtn.addEventListener("click", generateImage);
    el.newBtn.addEventListener("click", () => {
        el.resultPanel.classList.add("hidden");
        el.prompt.value = "";
        delete el.prompt.dataset.originalPrompt;
        el.enhanceHint.textContent = "AI-powered prompt optimization";
        showPromptAsTextarea();
        latestArtifactId = null;
        hideStatus();
    });
    el.approveBtn.addEventListener("click", () => approveCurrentArtifact(latestArtifactId));
    el.addReferenceBtn.addEventListener("click", () =>
        pickReferenceImages(generateReferences, el.referencePreview, true, showStatus, hideStatus));
    el.clearReferencesBtn.addEventListener("click", () => {
        generateReferences = [];
        renderReferencePreview(generateReferences, el.referencePreview);
    });

    el.studioUploadBtn.addEventListener("click", studioLoadImage);
    el.studioCaptureDepthBtn.addEventListener("click", studioCaptureDepth);
    el.studioClearSourceBtn.addEventListener("click", clearStudioSource);
    el.studioSourceImage.addEventListener("load", () =>
        applySelectedOutputAspect(
            el.studioSourceContainer,
            el.studioSourceImage,
            el.studioAspectSelect));
    el.studioAspectSelect.addEventListener("change", refreshPreviewFraming);
    el.studioModelSelect.addEventListener("change", () => {
        syncConfiguredImageForms();
        syncResolutionOptions();
        updateStudioInputMode();
    });
    el.studioEnhanceBtn.addEventListener("click", studioEnhancePrompt);
    el.studioGenerateBtn.addEventListener("click", studioGenerate);
    el.studioApproveBtn.addEventListener("click", () => approveCurrentArtifact(latestStudioArtifactId));
    el.revealResultBtn?.addEventListener("click", () => {
        if (latestArtifactId) bridgeCall("reveal_artifact_file", { artifact_id: latestArtifactId, role: latestArtifactRole || "image" }).catch(e => showStatus(e.message, "error"));
    });
    el.studioRevealResultBtn?.addEventListener("click", () => {
        if (latestStudioArtifactId) bridgeCall("reveal_artifact_file", { artifact_id: latestStudioArtifactId, role: latestStudioArtifactRole || "image" }).catch(e => showStudioStatus(e.message, "error"));
    });
    el.studioNewBtn.addEventListener("click", () => {
        el.studioResultPanel.classList.add("hidden");
        el.studioPrompt.value = "";
        latestStudioArtifactId = null;
        latestStudioArtifactRole = "image";
        hideStudioStatus();
    });
    el.studioAddReferenceBtn.addEventListener("click", () =>
        pickReferenceImages(studioReferences, el.studioReferencePreview, true, showStudioStatus, hideStudioStatus));
    el.studioClearReferencesBtn.addEventListener("click", () => {
        studioReferences = [];
        renderReferencePreview(studioReferences, el.studioReferencePreview);
    });

    el.studioPickGalleryBtn?.addEventListener("click", openStudioPicker);
    el.studioPickerClose?.addEventListener("click", closeStudioPicker);
    el.studioPickerModal?.querySelector(".modal-backdrop")?.addEventListener("click", closeStudioPicker);
    el.studioPickerGrid?.addEventListener("click", (e) => {
        if (!(e.target instanceof Element)) return;
        const cell = e.target.closest(".reconstruct-picker-cell");
        if (cell) selectStudioPickerArtifact(cell.dataset.artifactId);
    });
    document.addEventListener("keydown", (e) => {
        if (e.key === "Escape" && el.studioPickerModal && !el.studioPickerModal.classList.contains("hidden")) {
            closeStudioPicker();
        }
    });

    el.studioUseAsSourceBtn?.addEventListener("click", studioUseResultAsSource);
    el.studioOpenInGalleryBtn?.addEventListener("click", studioOpenResultInGallery);
    el.studioSendToReconstructBtn?.addEventListener("click", studioSendResultToReconstruct);
    el.studioRemoveBgBtn?.addEventListener("click", studioRemoveBackground);
    updateStudioOperationsEnabled();   // initial disabled state (no source yet)

    if (el.refreshGalleryBtn) el.refreshGalleryBtn.addEventListener("click", loadGallery);
    if (el.addMediaGalleryBtn) el.addMediaGalleryBtn.addEventListener("click", startMediaImport);
    if (el.refreshMediaImportsBtn) el.refreshMediaImportsBtn.addEventListener("click", loadMediaImportJobs);
    if (el.openArtifactsFolderBtn) el.openArtifactsFolderBtn.addEventListener("click", openArtifactsFolder);

    if (el.providerCredentials) {
        el.providerCredentials.addEventListener("click", handleProviderCredentialClick);
        el.providerCredentials.addEventListener("input", handleProviderCredentialInput);
    }

    if (el.toggleKeyBtn && el.apiKey) {
        el.toggleKeyBtn.addEventListener("click", () => {
            const isPassword = el.apiKey.type === "password";
            el.apiKey.type = isPassword ? "text" : "password";
        });
    }
    if (el.saveApiKeyBtn && el.apiKey) el.saveApiKeyBtn.addEventListener("click", saveApiKey);
    if (el.testApiKeyBtn && el.apiKey) el.testApiKeyBtn.addEventListener("click", testApiKey);

    el.modalClose.addEventListener("click", closeModal);
    el.modal.addEventListener("click", (e) => {
        // Close on click on the modal container OR the backdrop child;
        // ignore clicks on the .modal-content (where interactive
        // elements live).
        if (e.target === el.modal || e.target.classList.contains("modal-backdrop")) {
            closeModal();
        }
    });
    el.modalApproveBtn.addEventListener("click", () => {
        if (modalArtifact) approveCurrentArtifact(modalArtifact.artifact_id);
    });
    el.modalReconstructBtn?.addEventListener("click", () => {
        if (modalArtifact && canReconstructArtifact(modalArtifact)) {
            const artifact = modalArtifact;
            const role = modalDisplayRole || "image";
            closeModal();
            Reconstruct.presetSource(artifact, role);
        }
    });
    el.modalRevealBtn.addEventListener("click", revealCurrentArtifact);
    el.modalDeleteBtn.addEventListener("click", () => {
        if (modalArtifact) deleteCurrentArtifact(modalArtifact.artifact_id);
    });
    document.addEventListener("keydown", (e) => {
        if (e.key === "Escape" && !el.modal.classList.contains("hidden")) closeModal();
    });
    document.addEventListener("contextmenu", (e) => {
        if (e.target instanceof Element && e.target.closest("img")) e.preventDefault();
    });

    // Video view event wiring (PR-V3).
    Video.wireEvents();
    Reconstruct.wireEvents();

    // Initial loads.
    loadViewports().then(captureViewport).catch(() => {});
    loadSettingsOverview();
}

// Trigger called by switchView when entering the Video tab.
function loadVideoView() {
    Video.onEnter();
}

// ─── Video module (PR-V3) ───────────────────────────────────────────
//
// Video state lives in its own namespace to keep it cleanly separated
// from the image-side `modelCatalog` / `currentView` globals (Codex
// sign-off note: video uses full model_id and capability matrices, not
// the image side's short_name + supported_resolutions shape — sharing
// state would risk dropdown-sync breakage).
//
// All bridge calls go through the same `bridgeCall(op, args)` helper
// the image side uses; video op names match VideoOpHandler constants.

const Video = (() => {
    // Catalog + form state.
    let configuredForm = null, configuredSignature = null;
    let catalog = [];                 // VideoModelDescriptor projections.
    let catalogLoaded = false;
    let selectedCapability = null;
    let userPersonGenOverride = null;  // null = follow defaults; else sticky.
    let estimateTimer = null;
    let estimatePending = null;
    let confirmedEstimate = null;
    let submitPending = false;
    let selectedFraming = "fit", previewRevision = readPreviewRevision(), availabilityRevision = 0;
    let videoVisible = false, generateAwaiting = false;
    let framingState = { status: "idle", key: "", result: null, error: null, promise: null };
    let estimateState = { status: "idle", key: "", result: null, error: null, promise: null };

    // Frame-picker state.
    let pickerSlot = null;             // "start" | "end" | "reference"
    let startFrame = null;             // {kind, artifact_id, role, thumb_url?}
    let endFrame = null;
    let referenceFrames = [];

    // Queue state.
    /** @type {Map<string, {entry: object, pollerId?: number, polling: boolean}>} */
    const queue = new Map();
    const POLL_INTERVAL_MS = 1500;
    const TERMINAL_STATES = new Set([
        "complete", "error", "cancelled", "interrupted",
    ]);
    const IN_FLIGHT_STATES = new Set([
        "queued", "submitting", "polling", "downloading", "saving",
    ]);
    const FAILED_STATES = new Set(["error", "cancelled", "interrupted"]);
    let queueFilter = "active";

    // DOM cache (filled by cacheEls()).
    const ve = {};

    function cacheEls() {
        ve.configuredControls = $("video-configured-controls");
        ve.sourceVideo = $("video-source");
        ve.sourceVideo?.addEventListener("change", scheduleEstimate);
        ve.modelSelect = $("video-model-select");
        ve.modelHint = $("video-model-hint");
        ve.durationSelect = $("video-duration-select");
        ve.durationHint = $("video-duration-hint");
        ve.resolutionSelect = $("video-resolution-select");
        ve.aspectSelect = $("video-aspect-select");
        ve.personGenSelect = $("video-person-gen-select");
        ve.peopleHint = $("video-people-hint");
        ve.modeRadios = document.querySelectorAll('input[name="video-mode"]');
        ve.prompt = $("video-prompt");
        ve.promptHint = $("video-prompt-hint");
        ve.framesSection = $("video-frames-section");
        ve.startSlot = $("video-start-frame-slot");
        ve.startThumb = $("video-start-frame-thumb");
        ve.endSlot = $("video-end-frame-slot");
        ve.endThumb = $("video-end-frame-thumb");
        ve.referencesSlot = $("video-references-slot");
        ve.referencesPreview = $("video-references-preview");
        ve.referencesLabel = $("video-references-label");
        ve.addReferenceBtn = $("video-add-reference-btn");
        ve.clearFramesBtn = $("video-clear-frames");
        ve.costStrip = $("video-cost-strip");
        ve.costAmount = $("video-cost-amount");
        ve.costDetail = $("video-cost-detail");
        ve.generateBtn = $("video-generate-btn");
        ve.generateText = $("video-generate-text");
        ve.generateSpinner = $("video-generate-spinner");
        ve.statusMessage = $("video-status-message");
        ve.refreshQueueBtn = $("video-refresh-queue");
        ve.queueFilterButtons = document.querySelectorAll("[data-queue-filter]");
        ve.queueFilterSummary = $("video-queue-filter-summary");
        ve.queueList = $("video-queue-list");
        ve.queueWarnings = $("video-queue-warnings");

        ve.framing = $("video-framing"); ve.framingFit = $("video-framing-fit"); ve.framingFill = $("video-framing-fill");
        ve.framingFitPreview = $("video-framing-fit-preview"); ve.framingFillPreview = $("video-framing-fill-preview");
        ve.framingFitStatus = $("video-framing-fit-status"); ve.framingFillStatus = $("video-framing-fill-status");
        ve.preflightActions = $("video-preflight-actions"); ve.retryPreflight = $("video-retry-preflight");
        ve.useFit = $("video-use-fit"); ve.openSettings = $("video-open-settings");
        // Cost-confirm modal.
        ve.costModal = $("video-cost-modal");
        ve.costModalClose = $("video-cost-modal-close");
        ve.costModalAmount = $("video-cost-modal-amount");
        ve.costModalModel = $("video-cost-modal-model");
        ve.costModalResolution = $("video-cost-modal-resolution");
        ve.costModalDuration = $("video-cost-modal-duration");
        ve.costModalSource = $("video-cost-modal-source");
        ve.costBreakdownBody = $("video-cost-breakdown-body");
        ve.costCancelBtn = $("video-cost-cancel-btn");
        ve.costConfirmBtn = $("video-cost-confirm-btn");

        // Picker modal.
        ve.pickerModal = $("video-picker-modal");
        ve.pickerModalClose = $("video-picker-modal-close");
        ve.pickerTitle = $("video-picker-modal-title");
        ve.pickerGrid = $("video-picker-grid");
    }

    function wireEvents() {
        ve.modelSelect.addEventListener("change", onModelChange);
        ve.modeRadios.forEach(r => r.addEventListener("change", onModeChange));
        ve.durationSelect.addEventListener("change", scheduleEstimate);
        ve.resolutionSelect.addEventListener("change", () => {
            applyMust8sLock();
            scheduleEstimate();
        });
        ve.aspectSelect.addEventListener("change", scheduleEstimate);
        ve.personGenSelect.addEventListener("change", () => {
            // User override is sticky until model/mode/refs change.
            userPersonGenOverride = ve.personGenSelect.value;
            scheduleEstimate();
        });
        ve.prompt.addEventListener("input", () => {
            updateGenerateEnablement();
            scheduleEstimate();
        });
        ve.addReferenceBtn.addEventListener("click", () => openPicker("reference"));
        ve.clearFramesBtn.addEventListener("click", clearAllFrames);
        ve.framesSection.querySelectorAll(".btn-pick-frame").forEach(btn => {
            btn.addEventListener("click", () => openPicker(btn.dataset.slot));
        });
        ve.framesSection.querySelectorAll(".btn-clear-frame").forEach(btn => {
            btn.addEventListener("click", () => clearFrame(btn.dataset.slot));
        });
        for (const mode of ["fit", "fill"]) {
            const card = mode === "fit" ? ve.framingFit : ve.framingFill;
            card.addEventListener("click", () => selectFraming(mode));
            card.addEventListener("keydown", event => {
                if (!["ArrowLeft", "ArrowRight", "ArrowUp", "ArrowDown", "Home", "End"].includes(event.key)) return;
                event.preventDefault(); const next = event.key === "Home" ? "fit" : event.key === "End" ? "fill" : selectedFraming === "fit" ? "fill" : "fit";
                selectFraming(next); (next === "fit" ? ve.framingFit : ve.framingFill).focus();
            });
        }
        ve.retryPreflight.addEventListener("click", retryPreflight);
        ve.useFit.addEventListener("click", () => selectFraming("fit"));
        ve.openSettings.addEventListener("click", () => switchView("settings"));
        ve.generateBtn.addEventListener("click", onGenerateClicked);
        ve.refreshQueueBtn.addEventListener("click", refreshQueue);
        ve.queueFilterButtons.forEach(btn => {
            btn.addEventListener("click", () => setQueueFilter(btn.dataset.queueFilter));
        });

        // Cost modal.
        ve.costModalClose.addEventListener("click", closeCostModal);
        ve.costCancelBtn.addEventListener("click", closeCostModal);
        ve.costConfirmBtn.addEventListener("click", submitJob);
        ve.costModal.addEventListener("click", e => {
            if (e.target === ve.costModal
                || e.target.classList.contains("modal-backdrop")) {
                closeCostModal();
            }
        });

        // Picker modal.
        ve.pickerModalClose.addEventListener("click", closePicker);
        ve.pickerModal.addEventListener("click", e => {
            if (e.target === ve.pickerModal
                || e.target.classList.contains("modal-backdrop")) {
                closePicker();
            }
        });

        document.addEventListener("keydown", e => {
            if (e.key !== "Escape") return;
            if (!ve.costModal.classList.contains("hidden")) closeCostModal();
            else if (!ve.pickerModal.classList.contains("hidden")) closePicker();
        });
    }

    async function onEnter() {
        videoVisible = true; await refreshAvailability(); await refreshFramingPreview(); await refreshQueue();
        if (isFormReady()) scheduleEstimate();
    }
    function populateModelDropdown() {
        ve.modelSelect.innerHTML = catalog.map(m => {
            const cap = m.capability || {};
            const label = cap.name || m.model_id;
            const status = cap.status ? ` (${cap.status})` : "";
            const unavailable = m.new_submission_available === false;
            return `<option value="${escapeAttr(m.model_id)}"${unavailable ? " disabled" : ""}>${escapeHtml(label)} · ${escapeHtml(providerDisplayName(m.provider_name))}${escapeHtml(status)}${unavailable ? " · endpoint unavailable" : ""}</option>`;
        }).join("");
    }

    function currentModel() {
        const id = ve.modelSelect.value;
        return catalog.find(m => m.model_id === id) || null;
    }

    function onModelChange() {
        const m = currentModel();
        selectedCapability = m ? m.capability : null;
        document.getElementById("video-source-group")?.classList.add("hidden");
        if (syncConfiguredForm(m)) { scheduleEstimate(); return; }
        ve.modelHint.textContent = m
            ? `${m.provider_name} · ${String(m.pricing_kind || "configured").replace("_", " ")} · ${m.pricing_source}${m.new_submission_available === false ? " · " + (m.availability_reason || "unavailable") : ""}`
            : "";

        if (!selectedCapability) {
            disableForm();
            return;
        }

        // Reset user override on model change so the new model's
        // per-mode default applies (Codex sign-off table).
        userPersonGenOverride = null;
        // Frames may not be supported on the new model — drop them.
        if (!selectedCapability.supports_reference_images) {
            referenceFrames = [];
            renderReferenceFrames();
        }

        repopulateModeRadios();
        repopulateDurationSelect();
        repopulateResolutionSelect();
        repopulateAspectSelect();
        applyModeGating();
        applyMust8sLock();
        applyPersonGenDefault();
        updateGenerateEnablement();
        scheduleEstimate();
    }

    function syncConfiguredForm(model) {
        const descriptors = configuredOperations(model), signature = JSON.stringify(descriptors);
        if (signature !== configuredSignature) {
            configuredForm?.dispose(); configuredForm = null; configuredSignature = signature;
            if (descriptors.length) configuredForm = createConfiguredModelForm(ve.configuredControls, model, scheduleEstimate);
        }
        ve.configuredControls?.classList.toggle('hidden', !configuredForm);
        toggleConfiguredLegacy(['video-mode-options','video-duration-select','video-resolution-select','video-aspect-select','video-person-gen-select','video-prompt','video-frames-section'], !!configuredForm);
        if (configuredForm) ve.modelHint.textContent = `${model.provider_name} · ${configuredForm.descriptor.revision} · ${configuredForm.descriptor.pricing_status}`;
        return !!configuredForm;
    }

    function disableForm() {
        ve.durationSelect.innerHTML = '<option value="">—</option>';
        ve.resolutionSelect.innerHTML = '<option value="">—</option>';
        ve.aspectSelect.innerHTML = '<option value="">—</option>';
        ve.generateBtn.disabled = true;
    }

    function repopulateModeRadios() {
        const supported = new Set(selectedCapability.modes || ["t2v"]);
        ve.modeRadios.forEach(r => {
            const ok = supported.has(r.value);
            if (r.value === "edit" || r.value === "extend") r.closest("label")?.classList.toggle("hidden", !ok);
            r.disabled = !ok;
            // Switch to a supported mode if the previously-selected one
            // isn't in the new model's set.
            if (r.checked && !ok) r.checked = false;
        });
        if (![...ve.modeRadios].some(r => r.checked)) {
            const firstOk = [...ve.modeRadios].find(r => !r.disabled);
            if (firstOk) firstOk.checked = true;
        }
    }

    function repopulateDurationSelect() {
        const durations = (selectedCapability.durations || []).filter(d =>
            !currentModel()?.source_video_modes || !["extend", "interp"].includes(currentMode()) || d <= 10);
        const previous = parseInt(ve.durationSelect.value, 10);
        ve.durationSelect.innerHTML = durations
            .map(d => `<option value="${d}">${d}s</option>`).join("");
        const preferred = durations.includes(previous) ? previous : durations[durations.length - 1];
        if (preferred !== undefined) ve.durationSelect.value = String(preferred);
    }

    function repopulateResolutionSelect() {
        const resolutions = selectedCapability.resolutions || [];
        const previous = ve.resolutionSelect.value;
        ve.resolutionSelect.innerHTML = resolutions
            .map(r => `<option value="${escapeAttr(r)}">${escapeHtml(r)}</option>`).join("");
        ve.resolutionSelect.value = resolutions.includes(previous) ? previous : resolutions[0] || "";
    }

    function repopulateAspectSelect() {
        const aspects = selectedCapability.aspect_ratios || [];
        const previous = ve.aspectSelect.value;
        ve.aspectSelect.innerHTML = aspects
            .map(a => `<option value="${escapeAttr(a)}">${escapeHtml(a)}</option>`).join("");
        ve.aspectSelect.value = aspects.includes(previous) ? previous : aspects[0] || "";
    }

    function currentMode() {
        const checked = [...ve.modeRadios].find(r => r.checked);
        return checked ? checked.value : "t2v";
    }

    function onModeChange() {
        userPersonGenOverride = null; // Re-derive default for the new mode.
        repopulateDurationSelect();
        applyMust8sLock();
        applyModeGating();
        applyPersonGenDefault();
        updateGenerateEnablement();
        scheduleEstimate();
    }

    async function loadVideoSources() {
        const select = ve.sourceVideo;
        const previous = select.value;
        select.replaceChildren(new Option("Loading clips…", ""));
        try {
            const lists = await Promise.all(["generated_video", "imported_video"].map(kind =>
                bridgeCall("list_artifacts", {kind, limit: 100})));
            const clips = lists.flatMap(list => list.artifacts || [])
                .sort((a, b) => (b.created_at || "").localeCompare(a.created_at || ""));
            select.replaceChildren(new Option(clips.length ? "Choose a clip…" : "Import or generate a video first", ""));
            for (const clip of clips) {
                const summary = clip.metadata?.prompt || clip.metadata?.original_filename || clip.kind;
                select.add(new Option(String(summary).slice(0, 48) + " · " + clip.artifact_id.slice(0, 8), clip.artifact_id));
            }
            if (clips.some(clip => clip.artifact_id === previous)) select.value = previous;
        } catch (err) {
            select.replaceChildren(new Option("Gallery unavailable", ""));
            showVideoStatus(err.message, "error");
        }
        scheduleEstimate();
    }

    function applyModeGating() {
        const mode = currentMode();
        // T2V: no frame slots; I2V: start only; Interp: start + end.
        const allowStart = mode === "i2v" || mode === "interp";
        const allowEnd = mode === "interp";
        const omni = !!currentModel()?.source_video_modes;
        const sourceMode = mode === "edit" || mode === "extend";
        const allowRefs = !!selectedCapability?.supports_reference_images && (!omni || mode === "t2v");
        document.getElementById("video-source-group")?.classList.toggle("hidden", !sourceMode);
        ve.durationSelect.closest(".option-group")?.classList.toggle("hidden", mode === "edit");
        ve.aspectSelect.closest(".option-group")?.classList.toggle("hidden", sourceMode);
        ve.personGenSelect.closest(".option-group")?.classList.toggle("hidden", omni);
        if (sourceMode) loadVideoSources();
        if (!allowRefs && referenceFrames.length) { referenceFrames = []; renderReferenceFrames(); }

        // PR-V3 implementation review: slots use a .disabled class +
        // pointer-events:none rather than the [hidden] attribute. CSS
        // specificity on .video-frame-slot { display:flex } beats the
        // user-agent [hidden] { display:none } rule, so setting
        // hidden=true left the slot visually present and clickable —
        // the user could pick a start frame in T2V mode and submit a
        // request that the provider rejected. The .disabled class
        // gives a discoverable greyed-out treatment AND blocks
        // interaction at the CSS level, plus we disable the buttons
        // explicitly as defense-in-depth.
        applySlotEnablement(ve.startSlot, allowStart);
        applySlotEnablement(ve.endSlot, allowEnd);
        applySlotEnablement(ve.referencesSlot, allowRefs);
        if (selectedCapability) {
            ve.referencesLabel.textContent = `References (max ${selectedCapability.max_reference_images})`;
        }

        // The frames section is shown whenever ANY slot is allowed; if
        // the current model + mode combination has none, hide the
        // entire region (uses the codebase's .hidden class for
        // !important display:none — same trap as above otherwise).
        const anyAllowed = allowStart || allowEnd || allowRefs;
        ve.framesSection.classList.toggle("hidden", !anyAllowed);

        // Drop frames that don't apply to the new mode (data hygiene
        // even if the user never re-clicks Pick).
        if (!allowStart) startFrame = null;
        if (!allowEnd) endFrame = null;
        renderFrameThumb("start");
        renderFrameThumb("end");

        const promptRequired = isPromptRequiredForVideo(currentModel(), mode);
        if (promptRequired && mode === "t2v") {
            ve.promptHint.textContent = "Required for T2V.";
        } else if (promptRequired) {
            ve.promptHint.textContent = currentModel()?.source_video_modes ? "Describe the motion or change." : "Required for this fal model.";
        } else {
            ve.promptHint.textContent = "Optional for I2V/Interp.";
        }
    }

    function applySlotEnablement(slot, allowed) {
        if (!slot) return;
        slot.classList.toggle("disabled", !allowed);
        // Defense-in-depth: even if a future CSS rule un-blocks pointer
        // events on the slot, the buttons themselves stay disabled.
        slot.querySelectorAll("button").forEach(btn => {
            btn.disabled = !allowed;
        });
    }

    function isSlotAllowedNow(slot) {
        const mode = currentMode();
        if (slot === "start") return mode === "i2v" || mode === "interp";
        if (slot === "end") return mode === "interp";
        if (slot === "reference") {
            return !!(selectedCapability && selectedCapability.supports_reference_images);
        }
        return false;
    }

    function applyMust8sLock() {
        const tokens = (selectedCapability && selectedCapability.must_8s_with) || [];
        const res = ve.resolutionSelect.value;
        const hasRefs = referenceFrames.length > 0;
        const triggers = tokens.some(t =>
            (t === "1080p" && res === "1080p") ||
            (t === "4k" && res === "4k") ||
            (t === "referenceImages" && hasRefs));

        if (triggers && [...ve.durationSelect.options].some(o => o.value === "8")) {
            ve.durationSelect.value = "8";
            ve.durationSelect.disabled = true;
            ve.durationHint.textContent = "Locked to 8 s by capability.";
        } else {
            ve.durationSelect.disabled = false;
            ve.durationHint.textContent = "";
        }
    }

    // PR-V3 sign-off table: defaults vary by model family + mode + refs.
    //   Veo 2.x:  any                  → allow_adult
    //   Veo 3.x:  T2V w/o refs         → allow_all
    //   Veo 3.x:  T2V w/ refs          → allow_adult  (image-based)
    //   Veo 3.x:  I2V or Interp        → allow_adult
    function applyPersonGenDefault() {
        const selected = currentModel();
        const vertex = selected && selected.provider_name === "vertex_ai";
        ve.personGenSelect.disabled = !!(selected && selected.provider_name === "fal");
        if (ve.peopleHint) ve.peopleHint.textContent = selected && selected.provider_name === "fal"
            ? "fal Veo uses fixed audio, safety, and people defaults. Explicit Google people settings cannot fall back."
            : "Google defaults apply until you change People. An explicit choice is preserved and may prevent fal fallback.";
        if (![...ve.personGenSelect.options].some(option => option.value === "disallow")) {
            const option = document.createElement("option");
            option.value = "disallow"; option.textContent = "Disallow people";
            ve.personGenSelect.appendChild(option);
        }
        for (const option of ve.personGenSelect.options) {
            option.disabled = vertex ? !["allow_adult", "disallow"].includes(option.value) : option.value === "disallow";
            option.hidden = option.disabled;
        }
        if (userPersonGenOverride !== null && [...ve.personGenSelect.options].some(option => option.value === userPersonGenOverride && option.disabled))
            userPersonGenOverride = null;
        if (userPersonGenOverride !== null) {
            ve.personGenSelect.value = userPersonGenOverride;
            return;
        }
        const m = currentModel();
        if (!m) return;
        const isVeo2 = m.model_id.startsWith("veo-2");
        const mode = currentMode();
        const hasRefs = referenceFrames.length > 0;

        let def;
        if (vertex || isVeo2) {
            def = "allow_adult";
        } else if (mode === "t2v" && !hasRefs) {
            def = "allow_all";
        } else {
            def = "allow_adult";
        }
        ve.personGenSelect.value = def;
    }

    // ─── Frame picker ───────────────────────────────────────────────

    const GENERATED_VIDEO_FRAME_PICKER_ROLES = new Set(["start_frame", "end_frame"]);

    function isGeneratedVideoFramePickerRole(role) {
        return GENERATED_VIDEO_FRAME_PICKER_ROLES.has(role);
    }

    function buildFramePickerChoices(artifact) {
        if (!artifact || !artifact.artifact_id || !Array.isArray(artifact.files)) {
            return [];
        }

        if (isVideoArtifactKind(artifact.kind)) {
            return artifact.files
                .filter(file => file && isGeneratedVideoFramePickerRole(file.role))
                .map(file => ({
                    artifact,
                    role: file.role,
                    thumbRole: file.role,
                    label: file.role === "start_frame" ? "Start frame" : "End frame",
                }));
        }

        const role = pickDisplayRole(artifact) || "image";
        return [{
            artifact,
            role,
            thumbRole: role,
            label: artifact.kind || "",
        }];
    }

    async function openPicker(slot) {
        // Defense-in-depth: refuse to open the picker for a slot that's
        // not allowed in the current mode + capability combination.
        // applyModeGating already disables the slot's buttons, but a
        // keyboard-triggered click or a future bug-induced direct call
        // shouldn't be able to bypass the contract.
        if (!isSlotAllowedNow(slot)) {
            showVideoStatus(
                `'${slot}' is not available in the current mode.`,
                "error");
            return;
        }
        pickerSlot = slot;
        ve.pickerTitle.textContent = slot === "reference"
            ? "Pick a reference frame"
            : `Pick the ${slot} frame`;
        ve.pickerGrid.innerHTML = '<div class="gallery-empty"><span>Loading…</span></div>';
        ve.pickerModal.classList.remove("hidden");

        try {
            // Image artifacts are direct frame inputs. Video artifacts
            // are role-level candidates only when they already carry
            // frame-exact sidecars. `poster` stays display-only and
            // `video` stays playback-only.
            const [genData, capData, depthData, vidData, importedImageData, importedVideoData] = await Promise.all([
                bridgeCall("list_artifacts", { kind: "generated_image", limit: 100 }),
                bridgeCall("list_artifacts", { kind: "captured_viewport", limit: 100 }),
                bridgeCall("list_artifacts", { kind: "depth_map", limit: 100 }),
                bridgeCall("list_artifacts", { kind: "generated_video", limit: 100 }),
                bridgeCall("list_artifacts", { kind: "imported_image", limit: 100 }),
                bridgeCall("list_artifacts", { kind: "imported_video", limit: 100 }),
            ]);
            const items = [
                ...(genData.artifacts || []),
                ...(capData.artifacts || []),
                ...(depthData.artifacts || []),
                ...(vidData.artifacts || []),
                ...(importedImageData.artifacts || []),
                ...(importedVideoData.artifacts || []),
            ]
                .flatMap(buildFramePickerChoices)
                .sort((a, b) => {
                    const t = (b.artifact.created_at || "").localeCompare(a.artifact.created_at || "");
                    if (t !== 0) return t;
                    const idCompare = (b.artifact.artifact_id || "").localeCompare(a.artifact.artifact_id || "");
                    if (idCompare !== 0) return idCompare;
                    return (a.role || "").localeCompare(b.role || "");
                });
            if (items.length === 0) {
                ve.pickerGrid.innerHTML = `
                    <div class="gallery-empty">
                        <span>No image artifacts</span>
                        <p>Generate, capture, or import media. Videos need start/end frame sidecars.</p>
                    </div>`;
                return;
            }
            ve.pickerGrid.innerHTML = items.map(choice => {
                const artifact = choice.artifact;
                const url = `/blob/${encodeURIComponent(artifact.artifact_id)}/${encodeURIComponent(choice.thumbRole)}`;
                const when = formatTimestamp(artifact.created_at);
                const kind = artifact.kind || "";
                const label = choice.label || kind;
                return `
                    <div class="video-picker-item" data-id="${escapeAttr(choice.artifact.artifact_id)}" data-role="${escapeAttr(choice.role)}">
                        <div class="video-picker-thumb"><img src="${url}" alt="Picker thumbnail"></div>
                        <span class="video-picker-meta">${escapeHtml(kind)}</span>
                        <span class="video-picker-meta">${escapeHtml(label)}</span>
                        <span class="video-picker-meta">${escapeHtml(when)}</span>
                    </div>`;
            }).join("");
            ve.pickerGrid.querySelectorAll(".video-picker-item").forEach(item => {
                item.addEventListener("click", () => {
                    onArtifactPicked(item.dataset.id, item.dataset.role);
                });
            });
        } catch (e) {
            ve.pickerGrid.innerHTML =
                `<div class="gallery-empty"><span>${escapeHtml(e.message)}</span></div>`;
        }
    }

    function closePicker() {
        ve.pickerModal.classList.add("hidden");
        pickerSlot = null;
    }

    function onArtifactPicked(artifactId, role) {
        const ref = {
            kind: "artifact_id",
            artifact_id: artifactId,
            role,
            // Cached display URL. Not sent to the server — it's the
            // wire ref (kind/artifact_id/role) the C# parser accepts.
            thumb_url: `/blob/${encodeURIComponent(artifactId)}/${encodeURIComponent(role)}`,
        };
        if (pickerSlot === "start") {
            startFrame = ref;
            renderFrameThumb("start");
        } else if (pickerSlot === "end") {
            endFrame = ref;
            renderFrameThumb("end");
        } else if (pickerSlot === "reference") {
            const max = selectedCapability ? selectedCapability.max_reference_images : 0;
            if (referenceFrames.length >= max) {
                showVideoStatus(`Max ${max} reference frames for this model.`, "error");
                closePicker();
                return;
            }
            referenceFrames.push(ref);
            renderReferenceFrames();
            // Codex v3 review: reference-frame count changes recompute
            // the person_generation default (Veo 3.x T2V flips
            // allow_all → allow_adult once any reference is present).
            // Clear the sticky override so the new default applies.
            userPersonGenOverride = null;
            applyMust8sLock();
            applyPersonGenDefault();
        }
        closePicker();
        updateGenerateEnablement();
        scheduleEstimate();
    }

    function clearFrame(slot) {
        if (slot === "start") { startFrame = null; renderFrameThumb("start"); }
        if (slot === "end") { endFrame = null; renderFrameThumb("end"); }
        applyMust8sLock();
        applyPersonGenDefault();
        updateGenerateEnablement();
        scheduleEstimate();
    }

    function clearAllFrames() {
        startFrame = null;
        endFrame = null;
        referenceFrames = [];
        // Reference count just dropped to zero; flip back to the no-refs
        // default for the current model+mode.
        userPersonGenOverride = null;
        renderFrameThumb("start");
        renderFrameThumb("end");
        renderReferenceFrames();
        applyMust8sLock();
        applyPersonGenDefault();
        updateGenerateEnablement();
        scheduleEstimate();
    }

    function renderFrameThumb(slot) {
        const ref = slot === "start" ? startFrame : endFrame;
        const target = slot === "start" ? ve.startThumb : ve.endThumb;
        if (!target) return;
        if (ref && ref.thumb_url) {
            target.innerHTML = `<img src="${escapeAttr(ref.thumb_url)}" alt="${slot} frame thumbnail">`;
        } else {
            target.innerHTML = '<div class="video-frame-empty">none</div>';
        }
    }

    function renderReferenceFrames() {
        if (!ve.referencesPreview) return;
        ve.referencesPreview.innerHTML = referenceFrames.map((ref, i) => `
            <div class="reference-thumb">
                <img src="${escapeAttr(ref.thumb_url)}" alt="Reference">
                <button class="remove-ref" data-index="${i}" title="Remove">&times;</button>
            </div>`).join("");
        ve.referencesPreview.querySelectorAll(".remove-ref").forEach(btn => {
            btn.addEventListener("click", () => {
                referenceFrames.splice(parseInt(btn.dataset.index, 10), 1);
                renderReferenceFrames();
                // Reference removal also flips the person_generation
                // default (T2V w/ refs → T2V w/o refs on Veo 3.x).
                userPersonGenOverride = null;
                applyMust8sLock();
                applyPersonGenDefault();
                updateGenerateEnablement();
                scheduleEstimate();
            });
        });
    }

    // ─── Estimate / submit ──────────────────────────────────────────

    function buildProviderOptions(m) {
        if (m && (m.provider_name === "fal" || m.source_video_modes)) {
            return {};
        }
        if (m && /^veo-3\.1-(generate|fast-generate|lite-generate)-preview$/.test(m.model_id) && userPersonGenOverride === null) return {};
        return { person_generation: ve.personGenSelect.value };
    }

    function isPromptRequiredForVideo(m, mode) {
        return mode === "t2v" || !!(m && m.provider_name === "fal") || !!m?.source_video_modes;
    }

    function buildSubmitArgs() {
        if (configuredForm) {try {return configuredForm.request();}catch (_) {return null;}}
        if (!selectedCapability) return null;
        const m = currentModel();
        const mode = currentMode();
        const args = {
            model: m.model_id,
            mode,
            duration_seconds: parseInt(ve.durationSelect.value, 10),
            resolution: ve.resolutionSelect.value,
            aspect_ratio: ve.aspectSelect.value,
            options: buildProviderOptions(m),
            // PR-V3: number_of_videos locked to 1 — domain
            // CapabilityValidator rejects everything else.
            number_of_videos: 1,
        };
        const prompt = ve.prompt.value.trim();
        if (prompt) args.prompt = prompt;
        if (hasFramingFlow()) args.source_framing = selectedFraming;
        if (mode === "edit" || mode === "extend") {
            if (!ve.sourceVideo.value) return null;
            args.source_video = {kind: "artifact_id", artifact_id: ve.sourceVideo.value, role: "video"};
            delete args.aspect_ratio;
            if (mode === "edit") delete args.duration_seconds;
        }
        if (startFrame) args.start_frame = stripThumbUrl(startFrame);
        if (endFrame) args.end_frame = stripThumbUrl(endFrame);
        if (referenceFrames.length > 0) {
            args.reference_frames = referenceFrames.map(stripThumbUrl);
        }
        return args;
    }

    function stripThumbUrl(ref) {
        const { thumb_url, ...wire } = ref;
        return wire;
    }

    function isFormReady() {
        if (configuredForm) return !!buildSubmitArgs();
        if (!selectedCapability) return false;
        if (!ve.durationSelect.value) return false;
        if (!ve.resolutionSelect.value) return false;
        if (!ve.aspectSelect.value) return false;
        const mode = currentMode();
        if (isPromptRequiredForVideo(currentModel(), mode) && !ve.prompt.value.trim()) return false;
        if ((mode === "edit" || mode === "extend") && !ve.sourceVideo.value) return false;
        if (mode === "i2v" && !startFrame) return false;
        if (mode === "interp" && (!startFrame || !endFrame)) return false;
        return true;
    }

    function updateGenerateEnablement() {
        const framingReady = !hasFramingFlow() || selectedVariant()?.success === true;
        ve.generateBtn.disabled = submitPending || generateAwaiting || !isFormReady() || !!availabilityError() || !framingReady || estimateState.status === "failed";
        ve.generateSpinner.classList.toggle("hidden", !submitPending && !generateAwaiting);
        ve.generateText.textContent = generateAwaiting ? "Checking…" : "Generate";
    }

    function scheduleEstimate() {
        if (estimateTimer) clearTimeout(estimateTimer);
        estimateTimer = null; clearCachedEstimate();
        refreshFramingPreview(); renderFraming(); updateGenerateEnablement();
        if (!isFormReady()) { ve.costAmount.textContent = "—"; ve.costDetail.textContent = ""; return; }
        estimateTimer = setTimeout(() => { estimateTimer = null; runEstimate(); }, 250);
    }
    function clearCachedEstimate() {
        confirmedEstimate = null; delete ve.costStrip.dataset.lastEstimate; delete ve.costStrip.dataset.lastEstimateArgs;
        estimatePending = {}; estimateState = { status: "invalidated", key: "", result: null, error: null, promise: null };
        closeCostModal();
    }
    function runEstimate(force = false) {
        const args = buildSubmitArgs();
        if (!args || !isFormReady()) return Promise.resolve(null);
        const key = JSON.stringify(args);
        if (!force && estimateState.key === key && estimateState.status === "pending") return estimateState.promise;
        const token = {}; estimatePending = token;
        estimateState = { status: "pending", key, result: null, error: null, promise: null };
        ve.costAmount.textContent = "…"; ve.costDetail.textContent = "Checking estimate…";
        const work = (async () => {
            try {
                const unavailable = availabilityError(); if (unavailable) throw unavailable;
                if (hasFramingFlow()) {
                    await refreshFramingPreview();
                    if (estimatePending !== token || key !== JSON.stringify(buildSubmitArgs())) return null;
                    const selected = selectedVariant();
                    if (!selected?.success) throw selected?.error || framingState.error || { message: "Prepare the selected framing before estimating.", retryable: true };
                }
                const data = configuredForm ? await configuredForm.estimate("estimate_video_job") : await bridgeCall("estimate_video_job", args);
                if (!data) return null;
                if (estimatePending !== token || key !== JSON.stringify(buildSubmitArgs())) return null;
                if (!previewMatchesQuote(data)) throw { code: "invalid_request", detail_code: "estimate_stale", message: "Preview and estimate changed. Retry preparation and estimate.", retryable: true };
                estimateState = { status: "ready", key, result: data, error: null, promise: null };
                ve.costAmount.textContent = videoPriceLabel(data);
                ve.costDetail.textContent = configuredForm ? `${data.currency} · ${data.pricing?.source || ""}`
                    : `${quotedProviderLabel(data)}${data.resolution} · ${data.duration_seconds}s · ${data.number_of_videos}×`;
                ve.costStrip.dataset.lastEstimate = JSON.stringify(data); ve.costStrip.dataset.lastEstimateArgs = key;
                renderPreflightActions(null); ve.statusMessage.classList.add("hidden"); updateGenerateEnablement(); return data;
            } catch (error) {
                if (estimatePending !== token || key !== JSON.stringify(buildSubmitArgs())) return null;
                estimateState = { status: "failed", key, result: null, error, promise: null };
                delete ve.costStrip.dataset.lastEstimate; delete ve.costStrip.dataset.lastEstimateArgs;
                ve.costAmount.textContent = "—"; ve.costDetail.textContent = preflightText(error);
                configuredForm?.setValidation(error.field_errors || [{field:error.field || "estimate",message:error.message}]);
                showPreflightError(error); updateGenerateEnablement(); return null;
            }
        })();
        if (estimateState.status === "pending" && estimatePending === token) estimateState.promise = work;
        return work;
    }

    function formatDollars(n) {
        if (typeof n !== "number" || !Number.isFinite(n)) return "0.00";
        return n.toFixed(2);
    }

    function quotedProviderLabel(data) {
        return data.primary_provider ? providerDisplayName(data.primary_provider) + " · " : "";
    }

    function videoPriceLabel(data) {
        if (data.quote_fingerprint) return configuredPriceLabel(data);
        if (data.pricing?.pricing_source === "vertex-project-billing-unpriced")
            return "Billed to your Google Cloud project — price unavailable";
        if (typeof data.dollars_usd !== "number" || !Number.isFinite(data.dollars_usd)) return "Price unavailable";
        return (data.pricing_status === "estimated" ? "Est. $" : "$") + formatDollars(data.dollars_usd);
    }

    async function onGenerateClicked() {
        if (submitPending || generateAwaiting) return;
        const unavailable = availabilityError(); if (unavailable) { showPreflightError(unavailable); return; }
        const priorUnknown = [...queue.values()].some(job => job.entry.error?.submission_outcome_unknown === true);
        if (priorUnknown && !window.confirm("An earlier Google submission outcome is unknown; a new request may create another billed generation. Submit a deliberately new job?")) return;
        if (!isFormReady()) { showVideoStatus("Fill in the required fields first.", "error"); return; }
        if (estimateTimer) { clearTimeout(estimateTimer); estimateTimer = null; }
        generateAwaiting = true; updateGenerateEnablement();
        try { if (await ensureCurrentEstimate()) openCostModalIfHaveEstimate(); }
        finally { generateAwaiting = false; updateGenerateEnablement(); }
    }

    function openCostModalIfHaveEstimate() {
        const raw = ve.costStrip.dataset.lastEstimate;
        const cachedArgs = ve.costStrip.dataset.lastEstimateArgs;
        const currentArgs = JSON.stringify(buildSubmitArgs() || {});
        if (!raw || cachedArgs !== currentArgs || !previewMatchesQuote(JSON.parse(raw))) {
            if (estimateState.error) showPreflightError(estimateState.error);
            else showVideoStatus("Refresh the estimate before confirming.", "info");
            return;
        }
        const data = JSON.parse(raw);
        ve.costModalAmount.textContent = videoPriceLabel(data);
        ve.costModalModel.textContent = quotedProviderLabel(data) + (data.model || configuredForm?.descriptor.model_id || "—");
        ve.costModalResolution.textContent = data.resolution || "—";
        ve.costModalDuration.textContent =
            data.duration_seconds ? `${data.duration_seconds} s` : "—";
        ve.costModalSource.textContent =
            (data.pricing && (data.pricing.source || data.pricing.pricing_source)) || "—";
        confirmedEstimate = { data: JSON.parse(raw), args: cachedArgs };
        const routes = data.candidate_routes || [];
        const routeRows = routes.map(route => {
            const reason = route.eligible ? "" : " · " + (route.incompatible_reason || route.incompatible_field || "Incompatible settings");
            const price = route.eligible && typeof route.total === "number" ? "$" + formatDollars(route.total) : "Unavailable";
            return `<tr><td>${escapeHtml(providerDisplayName(route.provider))} · ${escapeHtml(route.model)}${escapeHtml(reason)}</td><td>${price}</td></tr>`;
        }).join("");
        ve.costBreakdownBody.innerHTML = routeRows || (data.pricing && data.pricing.pricing_source === "vertex-project-billing-unpriced" ? "" : (data.breakdown || []).map(row => `
            <tr>
                <td>${escapeHtml(row.label || "")}</td>
                <td class="video-cost-breakdown-amount">$${formatDollars(row.dollars_usd)}</td>
            </tr>`).join(""));
        if (typeof data.maximum_estimated_cost_usd === "number") ve.costModalAmount.textContent += ` · Maximum $${formatDollars(data.maximum_estimated_cost_usd)}`;
        if (data.pricing_status === "estimated" && data.pricing_note)
            ve.costBreakdownBody.innerHTML += '<tr><td colspan="2">' + escapeHtml(data.pricing_note) + '</td></tr>';
        if (data.clip_upload_note) ve.costBreakdownBody.innerHTML += '<tr><td colspan="2">' + escapeHtml(data.clip_upload_note) + '</td></tr>';
        if (currentModel()?.pricing_note) ve.costModalAmount.textContent += " · " + currentModel().pricing_note;
        ve.costModal.classList.remove("hidden");
    }

    function closeCostModal() {
        confirmedEstimate = null;
        ve.costModal.classList.add("hidden");
    }

    async function submitJob() {
        if (submitPending) return;
        const args = buildSubmitArgs();
        if (!args) return;
        // Defense-in-depth: even though openCostModalIfHaveEstimate gates
        // before opening, recheck right before the bridge call. If the
        // user changed a field while the modal was open, fail closed.
        const cachedArgs = ve.costStrip.dataset.lastEstimateArgs;
        if (!confirmedEstimate || confirmedEstimate.args !== JSON.stringify(args) || cachedArgs !== JSON.stringify(args) || !previewMatchesQuote(confirmedEstimate.data)) {
            closeCostModal();
            showVideoStatus(
                "Form changed since estimate — re-running estimate.",
                "error");
            scheduleEstimate();
            return;
        }
        const confirmed = confirmedEstimate.data;
        if (configuredForm) {
            try {Object.assign(args, configuredForm.confirmedRequest());}
            catch(e) {clearCachedEstimate();showVideoStatus(e.message,"error");return;}
            configuredForm.invalidate();
        } else if (confirmed.estimate_fingerprint) {
            args.estimate_fingerprint = confirmed.estimate_fingerprint;
            args.max_estimated_cost_usd = confirmed.maximum_estimated_cost_usd;
        }
        submitPending = true;
        updateGenerateEnablement();
        ve.costConfirmBtn.disabled = true;
        ve.costConfirmBtn.textContent = "Submitting…";
        try {
            const data = await bridgeCall("submit_video_job", args);
            closeCostModal();
            showVideoStatus(`Job ${data.job_id.slice(0, 8)}… queued.`, "success");
            // Optimistically add to the queue and start polling. The
            // first poll will replace the optimistic record with a
            // real one carrying request_summary etc.
            const optimistic = {
                job_id: data.job_id,
                state: data.state,
                updated_at: new Date().toISOString(),
                request_summary: {
                    model: args.model,
                    mode: args.mode,
                    duration_seconds: args.duration_seconds,
                    resolution: args.resolution,
                    aspect_ratio: args.aspect_ratio,
                },
                result_artifact_id: null,
                error: null,
            };
            queue.set(data.job_id, { entry: optimistic, polling: false });
            renderQueue();
            startPolling(data.job_id);
        } catch (e) {
            // PR-V3 Codex review: surface the typed `field` from
            // structured server errors so the user sees e.g.
            // "options.person_generation: ..." not just the bare message.
            applyVideoEvidence(e);
            configuredForm?.setValidation(e.field_errors || [{field:e.field || "generation",message:e.message}]);
            closeCostModal();
            clearCachedEstimate();
            const uncertainty = !e.code || e.submission_outcome_unknown;
            showVideoStatus(`Submit failed: ${errorToText(e)}${uncertainty ? " · Submission outcome may be unknown. Inspect history before deliberately starting another job." : " · Obtain a fresh estimate and confirm again."}`, "error");
            if (uncertainty) await refreshQueue();
        } finally {
            submitPending = false;
            if (configuredForm) clearCachedEstimate();
            updateGenerateEnablement();
            ve.costConfirmBtn.disabled = false;
            ve.costConfirmBtn.textContent = "Confirm & generate";
        }
    }

    function readPreviewRevision() {
        // A WebView document can reload while its managed surface stays alive.
        let stored = 0;
        try { stored = Number(window.sessionStorage?.getItem("rookVideoPreviewRevision")) || 0; } catch (_) { }
        return Math.max(Number.isSafeInteger(stored) && stored > 0 ? stored : 0, Date.now() * 1024);
    }
    function nextPreviewRevision() {
        previewRevision++;
        try { window.sessionStorage?.setItem("rookVideoPreviewRevision", String(previewRevision)); } catch (_) { }
        return previewRevision;
    }
    function hasFramingFlow() {
        if (configuredForm) return false;
        const id = currentModel()?.model_id || "";
        return /^(veo-3\.1-(generate|fast-generate|lite-generate)-preview|fal-ai\/veo3\.1(?:\/fast|\/lite)?)$/.test(id)
            && ["i2v", "interp"].includes(currentMode()) && referenceFrames.length === 0;
    }
    function previewArgs() {
        if (!hasFramingFlow() || !startFrame || currentMode() === "interp" && !endFrame) return null;
        const args = { model: currentModel().model_id, mode: currentMode(), resolution: ve.resolutionSelect.value, aspect_ratio: ve.aspectSelect.value,
            start_frame: stripThumbUrl(startFrame) };
        if (currentMode() === "interp") args.end_frame = stripThumbUrl(endFrame);
        return args;
    }
    function framingKey() { const args = previewArgs(); return args ? JSON.stringify(args) : ""; }
    function selectedVariant() { return framingState.status === "ready" && framingState.key === framingKey() ? framingState.result?.[selectedFraming] : null; }
    function preflightText(error) {
        const label = error?.field === "start_frame" ? "Start image" : error?.field === "end_frame" ? "End image" : "";
        return (label ? label + ": " : "") + (error?.message || "Image preparation failed. Retry preparation.");
    }
    function showPreflightError(error) {
        showVideoStatus(preflightText(error), "error"); renderPreflightActions(error);
    }
    function renderPreflightActions(error) {
        const retry = !!error;
        const fit = error?.action === "choose_fit" && selectedFraming === "fill" && framingState.result?.fit?.success === true;
        const settings = error?.action === "open_settings";
        ve.preflightActions.classList.toggle("hidden", !retry && !fit && !settings);
        ve.retryPreflight.classList.toggle("hidden", !retry);
        ve.useFit.classList.toggle("hidden", !fit);
        ve.openSettings.classList.toggle("hidden", !settings);
    }
    function renderFraming() {
        const visible = hasFramingFlow(); ve.framing.classList.toggle("hidden", !visible);
        for (const mode of ["fit", "fill"]) {
            const button = mode === "fit" ? ve.framingFit : ve.framingFill;
            const images = mode === "fit" ? ve.framingFitPreview : ve.framingFillPreview;
            const status = mode === "fit" ? ve.framingFitStatus : ve.framingFillStatus;
            button.setAttribute("aria-checked", String(mode === selectedFraming)); button.setAttribute("tabindex", mode === selectedFraming ? "0" : "-1");
            const variant = framingState.status === "ready" && framingState.key === framingKey() ? framingState.result?.[mode] : null;
            const failure = variant?.error || (framingState.status === "failed" ? framingState.error : null);
            button.dataset.failed = String(!!failure);
            status.textContent = failure ? preflightText(failure) : framingState.status === "pending" ? "Preparing preview…" : !previewArgs() ? "Choose source frames to preview." : "";
            const markup = variant?.success ? (variant.slots || []).map(slot => {
                const label = slot.role === "end_frame" ? "End image" : "Start image";
                return `<span class="video-framing-source"><span class="video-framing-source-label">${label}</span><img src="${escapeAttr(slot.preview_url)}" alt="${escapeAttr(mode === "fit" ? "Whole image with padding" : "Image cropped to the output frame")}"><span class="video-framing-dimensions">Source ${slot.original_width} × ${slot.original_height} → ${slot.width} × ${slot.height}${slot.upscaled ? " · Upscaled" : ""}</span></span>`;
            }).join("") : "";
            if (images.dataset.markup !== markup) {
              images.dataset.markup = markup;
              images.innerHTML = markup;
              const key = framingState.key, generation = previewRevision;
              images.querySelectorAll("img").forEach(image => image.addEventListener("error", () => {
                if (framingState.key !== key || framingState.status !== "ready" || generation !== previewRevision || framingState.result?.[mode] !== variant) return;
                const error = { message: "Preview expired or could not be loaded. Retry preparation.", retryable: true, framing_mode: mode };
                framingState = { ...framingState, result: { ...framingState.result, [mode]: { ...variant, success: false, slots: [], error } } };
                if (mode === selectedFraming) { clearCachedEstimate(); showPreflightError(error); }
                renderFraming(); updateGenerateEnablement();
              }));
            }
        }
        const failure = selectedVariant()?.error || framingState.error;
        if (visible && failure && !availabilityError()) showPreflightError(failure);
    }
    function selectFraming(mode) {
        if (!["fit", "fill"].includes(mode)) return;
        selectedFraming = mode; renderFraming(); scheduleEstimate();
    }
    function onLeave() {
        videoVisible = false; clearCachedEstimate();
        framingState = { status: "invalidated", key: "", result: null, error: null, promise: null };
        bridgeCall("preview_video_framing", { preview_revision: nextPreviewRevision(), cancel_only: true }).catch(() => {});
        renderFraming();
    }
    function refreshFramingPreview(force = false) {
        const args = previewArgs(), key = args ? JSON.stringify(args) : "";
        if (!videoVisible || !args) {
            if (framingState.key || framingState.status === "pending") {
                bridgeCall("preview_video_framing", { preview_revision: nextPreviewRevision(), cancel_only: true }).catch(() => {});
            }
            framingState = { status: "idle", key: "", result: null, error: null, promise: null }; renderFraming(); return Promise.resolve(null);
        }
        if (!force && framingState.key === key && ["pending", "ready", "failed"].includes(framingState.status)) return framingState.promise || Promise.resolve(framingState.result);
        const revision = nextPreviewRevision();
        framingState = { status: "pending", key, result: null, error: null, promise: null }; renderFraming(); updateGenerateEnablement();
        const work = (async () => {
            try {
                const data = await bridgeCall("preview_video_framing", { ...args, preview_revision: revision });
                if (revision !== previewRevision || key !== framingKey() || !videoVisible) return null;
                framingState = { status: "ready", key, result: data, error: null, promise: null }; renderFraming(); updateGenerateEnablement(); return data;
            } catch (error) {
                if (revision !== previewRevision || key !== framingKey() || !videoVisible) return null;
                framingState = { status: "failed", key, error, result: null, promise: null }; renderFraming(); showPreflightError(error); updateGenerateEnablement(); return null;
            }
        })();
        framingState.promise = work; return work;
    }
    function previewMatchesQuote(data) {
        if (!hasFramingFlow()) return true;
        const variant = selectedVariant(), evidence = data?.source_preparation;
        if (!variant?.success || evidence?.mode !== selectedFraming) return false;
        const slots = variant.slots || [], quoted = evidence.slots || [];
        return slots.length > 0 && slots.length === quoted.length && slots.every((slot, i) => slot.role === quoted[i].role
            && slot.sha256 === quoted[i].prepared_sha256 && slot.width === quoted[i].width && slot.height === quoted[i].height);
    }
    function availabilityError() {
        const model = currentModel();
        if (configuredForm && (configuredForm.descriptor.selectable === false || configuredForm.descriptor.status === "disabled" || configuredForm.descriptor.pricing_available === false))
            return {code:"dependency_unavailable",message:"Operation or pricing unavailable.",retryable:false};
        if (model?.can_generate !== false && model?.new_submission_available !== false) return null;
        return { code: "dependency_unavailable", detail_code: model.generation_unavailable_detail_code || "video_route_unavailable",
            message: model.generation_unavailable_reason || "This video endpoint is unavailable.", retryable: false,
            action: model.provider_name === "veo" && !model.credential_configured ? "open_settings" : undefined };
    }
    async function refreshAvailability() {
        if (!catalogLoaded && !videoVisible) return null;
        const revision = ++availabilityRevision;
        try {
            const data = await bridgeCall("list_video_models");
            if (revision !== availabilityRevision) return null;
            const selected = ve.modelSelect.value;
            showCatalogDiagnostics("video",data.catalog_diagnostics);
            catalog = [...(data.models || [])].sort((a, b) => {
                const rank = m => m.model_alias === "omni" && m.credential_configured ? providerRank(m.provider_name) : 10;
                return rank(a) - rank(b);
            });
            const first = !catalogLoaded; catalogLoaded = true;
            populateModelDropdown();
            ve.modelSelect.value = catalog.some(m => m.model_id === selected) ? selected : (catalog.find(m => m.new_submission_available !== false && m.can_generate !== false) || catalog[0])?.model_id || "";
            selectedCapability = currentModel()?.capability || null;
            if (first) onModelChange();
            else {
                clearCachedEstimate();
                syncConfiguredForm(currentModel());
                const m = currentModel(); ve.modelHint.textContent = m ? `${m.provider_name} · ${String(m.pricing_kind || "configured").replace("_", " ")} · ${m.pricing_source}` : "";
                updateGenerateEnablement();
            }
            const error = availabilityError(); if (error) showPreflightError(error);
            return data;
        } catch (error) { if (revision === availabilityRevision) showPreflightError(error); return null; }
    }
    async function retryPreflight() {
        clearCachedEstimate(); await refreshAvailability();
        await refreshFramingPreview(true); return runEstimate(true);
    }
    async function ensureCurrentEstimate() {
        const key = JSON.stringify(buildSubmitArgs() || {});
        if (estimateState.key === key && estimateState.status === "pending") return estimateState.promise;
        if (estimateState.key === key && estimateState.status === "ready" && previewMatchesQuote(estimateState.result)) return estimateState.result;
        if (estimateState.key === key && estimateState.status === "failed") { showPreflightError(estimateState.error); return null; }
        return runEstimate();
    }

    // ─── Queue ──────────────────────────────────────────────────────

    async function refreshQueue() {
        try {
            const data = await bridgeCall("list_video_jobs", { limit: 50 });
            // Reconcile: replace queue-state with fresh server state but
            // preserve in-flight pollers.
            const serverIds = new Set();
            (data.jobs || []).forEach(j => {
                serverIds.add(j.job_id);
                applyVideoEvidence(j);
                const existing = queue.get(j.job_id);
                queue.set(j.job_id, {
                    entry: j,
                    polling: existing ? existing.polling : false,
                });
            });
            // Drop optimistic-only entries the server didn't return
            // (would only happen if list ran before ledger saw the
            // submit, which the V1c ordering rules out).
            for (const id of [...queue.keys()]) {
                if (!serverIds.has(id)) queue.delete(id);
            }
            renderWarnings(data.warnings || []);
            renderQueue();
            // Resume polling for any in-flight jobs that lost their poller
            // (fresh page load, or the prior poller errored out).
            for (const [id, st] of queue) {
                if (IN_FLIGHT_STATES.has(st.entry.state) && !st.polling) {
                    startPolling(id);
                }
            }
        } catch (e) {
            showVideoStatus(`Queue refresh failed: ${errorToText(e)}`, "error");
        }
    }

    function startPolling(jobId) {
        const st = queue.get(jobId);
        if (!st || st.polling) return;
        st.polling = true;
        const tick = async () => {
            const cur = queue.get(jobId);
            if (!cur) return; // disappeared from queue
            try {
                const data = await bridgeCall("get_video_job", { job_id: jobId });
                applyVideoEvidence(data);
                cur.entry = {
                    ...cur.entry,
                    ...data,
                    state: data.state,
                    updated_at: new Date().toISOString(),
                    result_artifact_id: data.result_artifact_id || null,
                    error: data.error || null,
                };
                renderQueue();
                if (TERMINAL_STATES.has(data.state)) {
                    cur.polling = false;
                    if (data.state === "complete") {
                        // Refresh gallery if user is on Gallery view.
                        if (currentView === "gallery") loadGallery();
                    }
                    return;
                }
            } catch (e) {
                cur.polling = false;
                showVideoStatus(`Poll failed for ${jobId.slice(0, 8)}: ${errorToText(e)}`, "error");
                return;
            }
            // Schedule next tick with small jitter to avoid herding.
            const jitter = Math.floor(Math.random() * 400) - 200;
            setTimeout(tick, POLL_INTERVAL_MS + jitter);
        };
        tick();
    }

    async function cancelJob(jobId) {
        const entry = queue.get(jobId)?.entry;
        const localStop = entry && entry.request_summary && entry.request_summary.model.startsWith("vertex_ai/");
        if (!window.confirm(localStop ? "Stop local monitoring? The Google operation may continue and incur charges." : "Cancel this job?")) return;
        try {
            const result = await bridgeCall("cancel_video_job", { job_id: jobId });
            if (localStop && result.state === "interrupted")
                showVideoStatus("Local monitoring stopped. The Google operation may continue and incur charges.", "info");
            applyVideoEvidence(result);
            if (result.execution_stopped || configuredCancellationNotice(result)) showVideoStatus(videoExecutionNotice(result), "info");
            await refreshQueue();
            // Server has flipped state; let the next poll surface it.
            // No optimistic write — the cancel race is handled domain-
            // side and we want to display the authoritative outcome.
        } catch (e) {
            showVideoStatus(`Cancel failed: ${errorToText(e)} · ${configuredCancellationNotice(e)}`, "error");
            await refreshQueue();
        }
    }

    function setQueueFilter(filter) {
        if (!["active", "complete", "error", "all"].includes(filter)) return;
        queueFilter = filter;
        ve.queueFilterButtons.forEach(btn => {
            const isActive = btn.dataset.queueFilter === filter;
            btn.classList.toggle("active", isActive);
            btn.setAttribute("aria-pressed", isActive ? "true" : "false");
        });
        renderQueue();
    }

    function filterQueueEntries(entries) {
        switch (queueFilter) {
            case "active":
                return entries.filter(j => IN_FLIGHT_STATES.has(j.state));
            case "complete":
                return entries.filter(j => j.state === "complete");
            case "error":
                return entries.filter(j => FAILED_STATES.has(j.state));
            case "all":
            default:
                return entries;
        }
    }

    function updateQueueFilterCounts(entries) {
        const counts = {
            active: entries.filter(j => IN_FLIGHT_STATES.has(j.state)).length,
            complete: entries.filter(j => j.state === "complete").length,
            error: entries.filter(j => FAILED_STATES.has(j.state)).length,
            all: entries.length,
        };

        ve.queueFilterButtons.forEach(btn => {
            const count = btn.querySelector(".video-queue-filter-count");
            if (count) count.textContent = String(counts[btn.dataset.queueFilter] || 0);
        });
    }

    function renderQueueFilterSummary(entries) {
        const failedCount = entries.filter(j => FAILED_STATES.has(j.state)).length;
        if (!failedCount || queueFilter === "error" || queueFilter === "all") {
            ve.queueFilterSummary.classList.add("hidden");
            ve.queueFilterSummary.textContent = "";
            return;
        }

        ve.queueFilterSummary.classList.remove("hidden");
        ve.queueFilterSummary.textContent =
            `${failedCount} failed job${failedCount === 1 ? "" : "s"} hidden. Open Failed to inspect.`;
    }

    function applyQueueFilterClasses() {
        ve.queueList.classList.toggle("filter-error", queueFilter === "error");
        ve.queueList.classList.toggle("filter-all", queueFilter === "all");
    }

    function queueEmptyCopy() {
        switch (queueFilter) {
            case "active":
                return ["No active jobs", "Queued and running videos appear here."];
            case "complete":
                return ["No completed jobs", "Finished videos appear here."];
            case "error":
                return ["No failed jobs", "Failed, cancelled, and interrupted videos appear here."];
            case "all":
            default:
                return ["No jobs yet", "Generate a video to see it tracked here."];
        }
    }

    function renderQueue() {
        const entries = [...queue.values()]
            .map(st => st.entry)
            .sort((a, b) => (b.updated_at || "").localeCompare(a.updated_at || ""));
        const visibleEntries = filterQueueEntries(entries);

        updateQueueFilterCounts(entries);
        renderQueueFilterSummary(entries);
        applyQueueFilterClasses();

        if (visibleEntries.length === 0) {
            const [headline, detail] = queueEmptyCopy();
            ve.queueList.innerHTML = `
                <div class="video-queue-empty">
                    <span>${escapeHtml(headline)}</span>
                    <p>${escapeHtml(detail)}</p>
                </div>`;
            return;
        }

        ve.queueList.innerHTML = visibleEntries.map(j => {
            const inFlight = IN_FLIGHT_STATES.has(j.state);
            const summary = j.request_summary || {};
            const subtitle = [
                summary.model || "",
                summary.mode || "",
                summary.resolution ? `${summary.resolution} · ${summary.duration_seconds || "?"}s` : "",
            ].filter(Boolean).join(" · ");
            const errMsg = [j.error && j.error.message ? j.error.message : "", videoExecutionNotice(j)].filter(Boolean).join(" · ");

            const actions = [];
            if (inFlight) {
                const stopLabel = (summary.model || "").startsWith("vertex_ai/") ? "Stop monitoring" : "Cancel";
                actions.push(`<button class="btn btn-secondary btn-cancel-job" data-id="${escapeAttr(j.job_id)}">${stopLabel}</button>`);
            }
            if (j.state === "complete" && j.result_artifact_id) {
                actions.push(`<button class="btn btn-primary btn-open-job" data-id="${escapeAttr(j.result_artifact_id)}">Open</button>`);
            }

            return `
                <div class="video-queue-row state-${escapeAttr(j.state)}">
                    <div class="video-queue-row-main">
                        <div class="video-queue-row-state">${escapeHtml(j.state)}</div>
                        <div class="video-queue-row-id" title="${escapeAttr(j.job_id)}">${escapeHtml(j.job_id.slice(0, 8))}</div>
                        <div class="video-queue-row-summary">${escapeHtml(subtitle)}</div>
                        ${errMsg ? `<div class="video-queue-row-error" title="${escapeAttr(errMsg)}">${escapeHtml(errMsg)}</div>` : ""}
                    </div>
                    <div class="video-queue-row-actions">${actions.join("")}</div>
                </div>`;
        }).join("");

        ve.queueList.querySelectorAll(".btn-cancel-job").forEach(btn => {
            btn.addEventListener("click", () => cancelJob(btn.dataset.id));
        });
        ve.queueList.querySelectorAll(".btn-open-job").forEach(btn => {
            btn.addEventListener("click", async () => {
                // Switching to Gallery and opening the modal gives
                // unified playback + approve/delete controls.
                switchView("gallery");
                await loadGallery();
                openArtifactModal(btn.dataset.id);
            });
        });
    }

    function renderWarnings(warnings) {
        if (!warnings.length) {
            ve.queueWarnings.classList.add("hidden");
            ve.queueWarnings.textContent = "";
            return;
        }
        ve.queueWarnings.classList.remove("hidden");
        ve.queueWarnings.textContent =
            `Ledger warnings: ${warnings.length}. Some records may be omitted.`;
    }

    function showVideoStatus(message, type) {
        ve.statusMessage.textContent = message;
        ve.statusMessage.className = `status-message ${type || "info"}`;
        ve.statusMessage.classList.remove("hidden");
    }

    return {
        cacheEls,
        wireEvents,
        onEnter,
        onLeave,
        refreshAvailability,
    };
})();

// ─── Reconstruct module (image → 3D package) ────────────────────────
//
// Self-contained like `Video`: own state namespace, own DOM cache,
// driven on view-enter. All bridge calls go through
// `reconstructionBridgeCall(op, args)` on the dedicated "reconstruction"
// channel; op names match ReconstructionOpHandler constants.

function loadReconstructView() { Reconstruct.onEnter(); }

const Reconstruct = (() => {
    const POLL_INTERVAL_MS = 1500;
    const POLL_MAX_ATTEMPTS = 180;
    // cancelled is terminal-but-not-failed (All-only bucket); handled separately, NOT a failure.
    const TERMINAL_FAIL = new Set(["error", "interrupted"]);
    const ACTIVE_STATES = new Set(["queued", "running", "cancellation_requested"]);
    const FAILED_STATES = new Set(["error", "interrupted"]);
    const QUEUE_FILTERS = ["active", "complete", "failed", "all"];

    let models = [];
    let postprocessModels = [];
    let retopoFaceRange = { min: 500, max: 10000 };
    let modelsLoaded = false;
    // Uniform slot state — each filled entry: { artifact_id, role, previewSrc, label, kind }
    const slots = { front: null, left: null, right: null, back: null, top: null, bottom: null, left_front: null, right_front: null };
    let pickerTargetSlot = null;
    let pickerArtifactsById = {};
    let outputMode = "textured";  // "textured" | "geometry"
    let reconstructMode = "i3d";  // "t3d" | "i3d" | "mv3d"
    let currentPackageId = null;
    let currentResultAvailable = false;
    let currentResultPackage = null;
    let currentJobs = [];         // last-loaded job list (queue source of truth)
    let queueFilter = "active";   // active | complete | failed | all
    let pendingRecovery = null;   // { jobId, disposition, message } — survives onEnter() / resetResultForNewRun()
    const pendingRepairsByPackage = new Map(); // packageId -> Map<importId, receipt>
    const inFlightImports = new Set(); // packageIds currently importing
    let pendingQueueFilterOverride = null;
    let pendingGalleryOpen = false;
    let viewNavGen = 0;
    let enterSeq = 0;
    let inspector = null;
    let viewerWireframe = false;
    let viewerShading = "pbr";
    let isSubmitting = false;
    let resultViewGen = 0;
    let balanceReqSeq = 0;
    let activeTrackingCount = 0;
    let fallbackImgGen = 0;
    const inFlightPostprocess = new Set();
    const galleryFamilyCache = new Map();
    const dynamicOptionControls = new Map();

    const re = {};                // DOM cache

    function cacheEls() {
        re.sourceThumb = $("reconstruct-source-thumb");
        re.sourceLabel = $("reconstruct-source-label");
        re.chooseSourceBtn = $("reconstruct-choose-source");
        re.sourceClear = $("reconstruct-source-clear");
        re.pickerModal = $("reconstruct-picker-modal");
        re.pickerGrid = $("reconstruct-picker-grid");
        re.pickerClose = $("reconstruct-picker-close");
        re.balancePill = $("reconstruct-balance-pill");
        re.recoveryBanner = $("reconstruct-recovery-banner");
        re.recoveryText = $("reconstruct-recovery-text");
        re.recoveryInspect = $("reconstruct-recovery-inspect");
        re.recoveryDismiss = $("reconstruct-recovery-dismiss");
        re.studioRecoveryBanner = $("studio-recovery-banner");
        re.studioRecoveryText = $("studio-recovery-text");
        re.studioRecoveryInspect = $("studio-recovery-inspect");
        re.studioRecoveryDismiss = $("studio-recovery-dismiss");
        re.modelSelect = $("reconstruct-model-select");
        re.modelHint = $("reconstruct-model-hint");
        re.options = $("reconstruct-options");
        re.optGenerateTypeRow = $("reconstruct-opt-generate-type-row");
        re.optGenerateType = $("reconstruct-opt-generate-type");
        re.optEnablePbrRow = $("reconstruct-opt-enable-pbr-row");
        re.optEnablePbr = $("reconstruct-opt-enable-pbr");
        re.optFaceCountRow = $("reconstruct-opt-face-count-row");
        re.optFaceCount = $("reconstruct-opt-face-count");
        re.dynamicOptions = $("reconstruct-dynamic-options");
        re.modeSwitch = $("reconstruct-mode-radios");
        re.mvSlots = $("reconstruct-mv-slots");
        re.prompt = $("reconstruct-prompt");
        re.promptHint = $("reconstruct-prompt-hint");
        re.formPanel = document.querySelector(".reconstruct-form-panel");
        re.outputField = $("reconstruct-output-field");
        re.modeTextured = $("reconstruct-mode-textured");
        re.modeGeometry = $("reconstruct-mode-geometry");
        re.submitBtn = $("reconstruct-submit-btn");
        re.actionNote = $("reconstruct-action-note");
        re.statusMessage = $("reconstruct-status-message");
        re.resultPanel = $("reconstruct-result-panel");
        re.viewerWrap = $("reconstruct-viewer-wrap");
        re.viewerReset = $("reconstruct-viewer-reset");
        re.viewerWireframeBtn = $("reconstruct-viewer-wireframe");
        re.viewerShadingBtn = $("reconstruct-viewer-shading");
        re.viewerStats = $("reconstruct-viewer-stats");
        re.viewerCanvas = $("reconstruct-viewer-canvas");
        re.viewerFallback = $("reconstruct-viewer-fallback");
        re.viewerFallbackImg = $("reconstruct-viewer-fallback-img");
        re.viewerFallbackText = $("reconstruct-viewer-fallback-text");
        re.viewerStatus = $("reconstruct-viewer-status");
        re.resultThumb = $("reconstruct-result-thumb");
        re.resultMeta = $("reconstruct-result-meta");
        re.variantStrip = $("reconstruct-variant-strip");
        re.resultWarnings = $("reconstruct-result-warnings");
        re.retopoFaces = $("reconstruct-retopo-faces");
        re.retopoBtn = $("reconstruct-retopo-btn");
        re.convertFormat = $("reconstruct-convert-format");
        re.convertBtn = $("reconstruct-convert-btn");
        re.postprocessStatus = $("reconstruct-postprocess-status");
        re.importMode = $("reconstruct-import-mode");
        re.importTargetSize = $("reconstruct-import-target-size");
        re.importSizeAxis = $("reconstruct-import-size-axis");
        re.importGrounding = $("reconstruct-import-grounding");
        re.importLayer = $("reconstruct-import-layer");
        re.importBtn = $("reconstruct-import-btn");
        re.repairBtn = $("reconstruct-repair-btn");
        re.importStatus = $("reconstruct-import-status");
        re.jobsList = $("reconstruct-jobs-list");
        re.refreshJobsBtn = $("reconstruct-refresh-jobs");
        re.queueFilters = $("reconstruct-queue-filters");
        re.queueFilterSummary = $("reconstruct-queue-filter-summary");
    }

    function wireEvents() {
        re.modeSwitch.querySelectorAll(".seg-btn").forEach(b => b.addEventListener("click", () => setReconstructMode(b.dataset.mode)));
        re.chooseSourceBtn.addEventListener("click", () => openReconstructPicker("front"));
        re.sourceClear.addEventListener("click", () => clearSlot("front"));
        re.mvSlots.querySelectorAll("[data-slot]").forEach(slotDiv => {
            var s = slotDiv.dataset.slot;
            var pick = slotDiv.querySelector(".btn-slot-pick");
            var clear = slotDiv.querySelector(".btn-slot-clear");
            if (pick) pick.addEventListener("click", () => openReconstructPicker(s));
            if (clear) clear.addEventListener("click", () => clearSlot(s));
        });
        re.pickerClose.addEventListener("click", closeReconstructPicker);
        re.pickerModal.querySelector(".modal-backdrop").addEventListener("click", closeReconstructPicker);
        re.pickerGrid.addEventListener("click", (e) => {
            if (!(e.target instanceof Element)) return;
            const cell = e.target.closest(".reconstruct-picker-cell");
            if (!cell) return;
            const a = pickerArtifactsById[cell.dataset.artifactId];
            if (a) { fillSlot(pickerTargetSlot, a); closeReconstructPicker(); }
        });
        document.addEventListener("keydown", (e) => {
            if (e.key === "Escape" && re.pickerModal && !re.pickerModal.classList.contains("hidden")) {
                closeReconstructPicker();
            }
        });
        const handleRecoveryInspectClick = () => {
            if (!pendingRecovery) return;
            if (pendingRecovery.jobId) {
                inspectRecoveredJob(pendingRecovery.jobId);
                return;
            }
            if (typeof switchView === "function" && currentView !== "reconstruct") {
                pendingQueueFilterOverride = "all";
                switchView("reconstruct");
            }
            setQueueFilter("all");
            loadJobs();
        };
        if (re.recoveryInspect) re.recoveryInspect.addEventListener("click", handleRecoveryInspectClick);
        if (re.recoveryDismiss) re.recoveryDismiss.addEventListener("click", hideRecoveryBanner);
        if (re.studioRecoveryInspect) re.studioRecoveryInspect.addEventListener("click", handleRecoveryInspectClick);
        if (re.studioRecoveryDismiss) re.studioRecoveryDismiss.addEventListener("click", hideRecoveryBanner);
        re.modeTextured.addEventListener("click", () => setOutputMode("textured"));
        re.modeGeometry.addEventListener("click", () => setOutputMode("geometry"));
        re.submitBtn.addEventListener("click", submit);
        re.modelSelect.addEventListener("change", () => { updateModelHint(); renderModelOptions(); });
        re.optGenerateType.addEventListener("change", applyGenerateTypeGating);
        if (re.viewerReset) re.viewerReset.addEventListener("click", () => { if (inspector) inspector.resetView(); });
        if (re.viewerWireframeBtn) re.viewerWireframeBtn.addEventListener("click", () => {
            viewerWireframe = !viewerWireframe;
            re.viewerWireframeBtn.setAttribute("aria-pressed", String(viewerWireframe));
            re.viewerWireframeBtn.classList.toggle("active", viewerWireframe);
            if (inspector) inspector.setWireframe(viewerWireframe);
        });
        if (re.viewerShadingBtn) re.viewerShadingBtn.addEventListener("click", () => {
            viewerShading = viewerShading === "clay" ? "pbr" : "clay";
            re.viewerShadingBtn.setAttribute("aria-pressed", String(viewerShading === "clay"));
            re.viewerShadingBtn.classList.toggle("active", viewerShading === "clay");
            if (inspector) inspector.setShadingMode(viewerShading);
        });
        if (re.variantStrip) re.variantStrip.addEventListener("click", (e) => {
            if (!(e.target instanceof Element)) return;
            const pill = e.target.closest(".reconstruct-variant-pill");
            if (pill && pill.dataset.jobId) openJobResult(pill.dataset.jobId);
        });
        if (re.retopoBtn) re.retopoBtn.addEventListener("click", () => {
            const faces = parseInt(re.retopoFaces && re.retopoFaces.value, 10);
            if (!Number.isFinite(faces) || faces < retopoFaceRange.min || faces > retopoFaceRange.max) {
                if (re.postprocessStatus) {
                    re.postprocessStatus.textContent = `Quads must be between ${retopoFaceRange.min} and ${retopoFaceRange.max}.`;
                }
                return;
            }
            runPostprocess("retopology", { quad: true, face_limit: faces });
        });
        if (re.convertBtn) re.convertBtn.addEventListener("click", () => {
            const fmt = (re.convertFormat && re.convertFormat.value) || "FBX";
            runPostprocess("convert", { target_format: fmt });
        });
        re.importBtn.addEventListener("click", importPackage);
        if (re.repairBtn) re.repairBtn.addEventListener("click", repairProvenance);
        re.refreshJobsBtn.addEventListener("click", loadJobs);
        re.jobsList.addEventListener("click", (e) => {
            if (!(e.target instanceof Element)) return;
            const cancelBtn = e.target.closest(".reconstruct-queue-cancel");
            if (cancelBtn) {
                // Disable immediately so the in-flight button cannot be double-clicked.
                cancelBtn.disabled = true;
                cancelBtn.textContent = "Canceling…";
                cancelQueueJob(cancelBtn.dataset.id, cancelBtn);
                return;
            }
            const openBtn = e.target.closest(".reconstruct-queue-open");
            if (openBtn) { openJobResult(openBtn.dataset.id); return; }
            const resumeBtn = e.target.closest(".reconstruct-queue-resume");
            if (resumeBtn && resumeBtn.dataset.id) {
                const myGen = ++resultViewGen;
                showReconstructStatus("Resuming status check…", "info");
                poll(resumeBtn.dataset.id, myGen).catch(err => {
                    if (myGen === resultViewGen) showReconstructStatus(errorToText(err), "error");
                });
                return;
            }
            if (!e.target.closest("button")) {
                const row = e.target.closest(".reconstruct-queue-row.is-openable");
                if (row && row.dataset.jobId) {
                    openJobResult(row.dataset.jobId);
                }
            }
        });
        re.queueFilters.addEventListener("click", (e) => {
            if (!(e.target instanceof Element)) return;
            const btn = e.target.closest(".reconstruct-queue-filter");
            if (btn && btn.dataset.queueFilter) setQueueFilter(btn.dataset.queueFilter);
        });
    }

    function reportUncertainJob(jobId, message, disposition = "unknown") {
        const hasId = Boolean(jobId && String(jobId).trim());
        const disp = disposition || "unknown";
        if (!hasId && disp !== "unknown" && disp !== "accepted") return;
        const cleanId = hasId ? String(jobId).trim() : null;
        let bannerText;
        if (disp === "accepted") {
            bannerText = cleanId
                ? `Job ${cleanId.slice(0, 8)} was accepted; monitoring timed out (${message || "timeout"}). Inspect the job instead of resubmitting.`
                : `Job was accepted; monitoring timed out (${message || "timeout"}). Check Job History instead of resubmitting.`;
        } else {
            bannerText = cleanId
                ? `Submission outcome indeterminate for job ${cleanId.slice(0, 8)} (${message || "timeout"}). Do not blind-retry — inspect the job first.`
                : `Submission outcome indeterminate (${message || "timeout"}). Do not blind-retry — check Job History first.`;
        }
        pendingRecovery = {
            jobId: cleanId,
            disposition: disp,
            message: bannerText,
        };
        renderRecoveryBanners();
    }

    function hideRecoveryBanner() {
        pendingRecovery = null;
        renderRecoveryBanners();
    }

    function renderRecoveryBanners() {
        const show = !!(pendingRecovery && (pendingRecovery.jobId || pendingRecovery.message));
        const actionLabel = pendingRecovery && pendingRecovery.jobId ? "Inspect Job" : "View Job History";
        if (re.recoveryBanner) {
            if (re.recoveryText) re.recoveryText.textContent = show ? pendingRecovery.message : "";
            if (re.recoveryInspect) re.recoveryInspect.textContent = actionLabel;
            re.recoveryBanner.classList.toggle("hidden", !show);
        }
        if (re.studioRecoveryBanner) {
            if (re.studioRecoveryText) re.studioRecoveryText.textContent = show ? pendingRecovery.message : "";
            if (re.studioRecoveryInspect) re.studioRecoveryInspect.textContent = actionLabel;
            re.studioRecoveryBanner.classList.toggle("hidden", !show);
        }
    }

    async function inspectRecoveredJob(jobId) {
        if (!jobId) return;
        const myGen = ++resultViewGen;
        const startDisp = (pendingRecovery && pendingRecovery.jobId === jobId && pendingRecovery.disposition) || "accepted";
        if (typeof switchView === "function" && currentView !== "reconstruct") {
            pendingQueueFilterOverride = "all";
            switchView("reconstruct");
        }
        const myNavGen = viewNavGen;
        setQueueFilter("all");
        activeTrackingCount++;
        try {
            await loadJobs();
            if (myGen !== resultViewGen) return;
            await poll(jobId, myGen, startDisp, myNavGen);
        } catch (err) {
            if (myGen === resultViewGen) showReconstructStatus(errorToText(err), "error");
        } finally {
            activeTrackingCount--;
        }
    }

    async function refreshProviderBalance() {
        if (!re.balancePill) return;
        const reqSeq = ++balanceReqSeq;
        try {
            const bal = await reconstructionBridgeCall("provider_balance", { provider: "tripo" });
            if (reqSeq !== balanceReqSeq) return;
            if (bal && bal.available && typeof bal.balance === "number") {
                const unit = bal.unit || "credits";
                re.balancePill.textContent = `Tripo ${Math.round(bal.balance * 10) / 10} ${unit}`;
                re.balancePill.classList.remove("hidden");
                return;
            }
        } catch (_) {
            if (reqSeq !== balanceReqSeq) return;
        }
        re.balancePill.classList.add("hidden");
    }

    async function onEnter() {
        const myEnter = ++enterSeq;
        const genBeforeEnter = resultViewGen;
        const hadOverride = Boolean(pendingQueueFilterOverride);
        const initialFilter = pendingQueueFilterOverride || "active";
        pendingQueueFilterOverride = null;
        if (inspector && typeof inspector.setActive === "function") {
            inspector.setActive(true);
        }
        setQueueFilter(initialFilter);
        await loadModels();
        if (myEnter !== enterSeq) return;
        setReconstructMode(reconstructMode);
        renderSlot("front");
        renderRecoveryBanners();
        await loadJobs();
        if (myEnter !== enterSeq) return;
        if (!hadOverride
            && queueFilter === "active"
            && currentJobs.filter(j => inBucket(j, "active")).length === 0
            && currentJobs.some(j => inBucket(j, "complete"))) {
            setQueueFilter("complete");
        }
        if (!pendingGalleryOpen
            && !currentPackageId
            && activeTrackingCount === 0
            && resultViewGen === genBeforeEnter
            && !pendingRecovery) {
            const completeJobs = currentJobs.filter(j =>
                j && j.state === "complete" && j.result_available
                && j.result_kind !== "preprocessed_image"
                && j.operation !== "remove_background");
            const previewable = completeJobs.find(j =>
                j.primary_format !== "STL"
                && j.primary_format !== "USDZ"
                && (typeof j.primary_asset_bytes !== "number" || j.primary_asset_bytes <= 50000000));
            const autoPick = previewable || completeJobs[0];
            if (autoPick && autoPick.job_id) {
                openJobResult(autoPick.job_id);
            }
        }
        refreshProviderBalance();
    }

    function onLeave() {
        viewNavGen++;
        if (inspector && typeof inspector.setActive === "function") {
            inspector.setActive(false);
        }
    }

    function showReconstructStatus(message, type) {
        re.statusMessage.textContent = message;
        re.statusMessage.className = `status-message ${type || "info"}`;
        re.statusMessage.classList.remove("hidden");
    }

    function setOutputMode(mode) {
        outputMode = mode === "geometry" ? "geometry" : "textured";
        const textured = outputMode === "textured";
        re.modeTextured.classList.toggle("active", textured);
        re.modeGeometry.classList.toggle("active", !textured);
        re.modeTextured.setAttribute("aria-checked", String(textured));
        re.modeGeometry.setAttribute("aria-checked", String(!textured));
    }

    function modelsForMode(mode) {
        if (mode === "t3d") {
            return models.filter(m => m.input && m.input.mode === "text_only");
        }
        if (mode === "mv3d") {
            return models.filter(m => m.supports_multi_view);
        }
        return models.filter(m =>
            !(m.input && m.input.mode === "text_only")
            && !(m.input && typeof m.input.min_views === "number" && m.input.min_views > 1)
            && m.supports_single_image !== false);
    }

    function updateReconstructActionForMode(mode) {
        const available = modelsForMode(mode);
        re.submitBtn.textContent = "Reconstruct";
        if (available.length === 0) {
            re.submitBtn.disabled = true;
            re.actionNote.textContent = "No models available for this mode yet";
        } else {
            re.submitBtn.disabled = isSubmitting;
            re.actionNote.textContent = "";
        }
    }

    function updateReconstructModelForMode(mode) {
        const filtered = modelsForMode(mode);
        if (filtered.length === 0) {
            re.modelSelect.innerHTML = "<option value=\"\" disabled selected>No models available for this mode yet</option>";
        } else {
            const current = re.modelSelect.value;
            re.modelSelect.innerHTML = filtered.map(buildModelOption).join("");
            const keep = filtered.some(m => m.model_id === current);
            re.modelSelect.value = keep ? current : filtered[0].model_id;
        }
        updateModelHint();
    }

    const RECONSTRUCT_PROMPT_HINT = {
        t3d: "Required for text-to-3D.",
        i3d: "Optional for image modes.",
        mv3d: "Optional for image modes.",
    };
    function setReconstructMode(mode) {
        reconstructMode = mode;
        re.formPanel.setAttribute("data-mode", mode);
        re.modeSwitch.querySelectorAll(".seg-btn").forEach(b => {
            const on = b.dataset.mode === mode;
            b.classList.toggle("active", on);
            b.setAttribute("aria-checked", on ? "true" : "false");
        });
        re.promptHint.textContent = RECONSTRUCT_PROMPT_HINT[mode] || "";
        updateReconstructActionForMode(mode);
        updateReconstructModelForMode(mode);
        renderModelOptions();
    }

    function applySlotAndPromptCapabilities(model) {
        if (re.mvSlots) {
            const declaredSlots = (reconstructMode === "mv3d" && model && model.input && Array.isArray(model.input.view_slots))
                ? new Set(model.input.view_slots.map(s => s.role))
                : null;
            re.mvSlots.querySelectorAll("[data-slot]").forEach(slotDiv => {
                const hidden = declaredSlots ? !declaredSlots.has(slotDiv.dataset.slot) : false;
                slotDiv.classList.toggle("hidden", hidden);
            });
        }
        if (re.prompt) {
            const promptUnsupported = reconstructMode !== "t3d" && Boolean(model && model.prompt && model.prompt.supported === false);
            re.prompt.disabled = promptUnsupported;
            if (re.promptHint && promptUnsupported) {
                re.promptHint.textContent = "Prompt not supported for this image model.";
            } else if (re.promptHint) {
                re.promptHint.textContent = RECONSTRUCT_PROMPT_HINT[reconstructMode] || "";
            }
        }
    }

    // Renders the catalog-driven option controls for the selected model. Models without an
    // options block hide the container and keep the legacy textured/geometry path.
    function renderModelOptions() {
        const model = selectedModel();
        applySlotAndPromptCapabilities(model);
        if (!re.options) return;
        const opts = (model && Array.isArray(model.options)) ? model.options : null;
        if (re.dynamicOptions) {
            re.dynamicOptions.innerHTML = "";
            dynamicOptionControls.clear();
        }
        if (!opts || opts.length === 0) {
            re.options.classList.add("hidden");
            // Legacy model: the textured/geometry Output control is the real control — show it.
            if (re.outputField) re.outputField.classList.remove("hidden");
            return;
        }
        re.options.classList.remove("hidden");
        // Catalog model: declared options are authoritative — hide the legacy Output control.
        if (re.outputField) re.outputField.classList.add("hidden");

        const declaredKeys = new Set(opts.map(o => o.key));
        if (re.optGenerateTypeRow) re.optGenerateTypeRow.classList.toggle("hidden", !declaredKeys.has("generate_type"));
        if (re.optEnablePbrRow) re.optEnablePbrRow.classList.toggle("hidden", !declaredKeys.has("enable_pbr"));
        if (re.optFaceCountRow) re.optFaceCountRow.classList.toggle("hidden", !declaredKeys.has("face_count"));

        const extraOpts = [];
        for (const d of opts) {
            if (d.key === "generate_type") {
                re.optGenerateType.innerHTML = (d.allowed_values || [])
                    .map(v => `<option value="${escapeAttr(v)}">${escapeHtml(v)}</option>`).join("");
                if (d.default != null) re.optGenerateType.value = String(d.default);
            } else if (d.key === "enable_pbr") {
                re.optEnablePbr.checked = d.default === true;
            } else if (d.key === "face_count") {
                if (d.min != null) re.optFaceCount.min = d.min;
                if (d.max != null) re.optFaceCount.max = d.max;
                if (d.step != null) re.optFaceCount.step = d.step;
                if (d.default != null) re.optFaceCount.value = d.default;
            } else {
                extraOpts.push(d);
            }
        }

        if (re.dynamicOptions && extraOpts.length > 0) {
            for (const d of extraOpts) {
                const row = document.createElement("div");
                row.className = "reconstruct-option-row";
                const id = `reconstruct-opt-${d.key}`;
                const label = document.createElement("label");
                label.className = "reconstruct-option-label";
                label.setAttribute("for", id);
                label.textContent = d.label || d.key;
                row.appendChild(label);

                let input;
                if (d.kind === "boolean") {
                    input = document.createElement("input");
                    input.type = "checkbox";
                    input.id = id;
                    input.checked = d.default === true;
                    input.addEventListener("change", applyGenerateTypeGating);
                    row.appendChild(input);
                } else if (d.kind === "enum") {
                    const wrap = document.createElement("div");
                    wrap.className = "select-wrapper";
                    input = document.createElement("select");
                    input.id = id;
                    input.innerHTML = (d.allowed_values || [])
                        .map(v => `<option value="${escapeAttr(v)}">${escapeHtml(v)}</option>`).join("");
                    if (d.default != null) input.value = String(d.default);
                    input.addEventListener("change", applyGenerateTypeGating);
                    wrap.appendChild(input);
                    row.appendChild(wrap);
                } else if (d.kind === "string") {
                    input = document.createElement("textarea");
                    input.id = id;
                    input.rows = 2;
                    if (d.default != null) input.value = String(d.default);
                    input.addEventListener("input", applyGenerateTypeGating);
                    row.appendChild(input);
                } else {
                    input = document.createElement("input");
                    input.type = "number";
                    input.id = id;
                    if (d.min != null) input.min = d.min;
                    if (d.max != null) input.max = d.max;
                    if (d.step != null) input.step = d.step;
                    if (d.default != null) input.value = d.default;
                    input.addEventListener("input", applyGenerateTypeGating);
                    row.appendChild(input);
                }
                re.dynamicOptions.appendChild(row);
                dynamicOptionControls.set(d.key, { descriptor: d, input, row });
            }
            re.dynamicOptions.classList.remove("hidden");
        } else if (re.dynamicOptions) {
            re.dynamicOptions.classList.add("hidden");
        }
        applyGenerateTypeGating();
    }

    function readRawOptionValue(key) {
        if (dynamicOptionControls.has(key)) {
            const { descriptor, input } = dynamicOptionControls.get(key);
            if (descriptor.kind === "boolean") return Boolean(input.checked);
            if (descriptor.kind === "integer") {
                const n = parseInt(input.value, 10);
                return Number.isNaN(n) ? null : n;
            }
            return input.value;
        }
        if (key === "generate_type" && re.optGenerateType) return re.optGenerateType.value;
        if (key === "enable_pbr" && re.optEnablePbr) return Boolean(re.optEnablePbr.checked);
        if (key === "face_count" && re.optFaceCount) {
            const fc = parseInt(re.optFaceCount.value, 10);
            return Number.isNaN(fc) ? null : fc;
        }
        return null;
    }

    function applyGenerateTypeGating() {
        if (re.optGenerateType && re.optEnablePbrRow && !re.optGenerateTypeRow?.classList.contains("hidden")) {
            const geometry = re.optGenerateType.value === "Geometry";
            re.optEnablePbr.disabled = geometry;
            if (geometry) re.optEnablePbr.checked = false;
        }
        for (const { descriptor, input, row } of dynamicOptionControls.values()) {
            const rule = descriptor.ignored_when;
            let disabled = false;
            if (rule && rule.key) {
                const controllingVal = readRawOptionValue(rule.key);
                disabled = controllingVal === rule.equals;
            }
            input.disabled = disabled;
            row.classList.toggle("hidden", disabled);
        }
    }

    function optionsForMode() {
        const model = selectedModel();
        if (model && Array.isArray(model.options) && model.options.length > 0) {
            const o = {};
            const declaredKeys = new Set(model.options.map(d => d.key));
            if (declaredKeys.has("generate_type") && re.optGenerateType.value) {
                o.generate_type = re.optGenerateType.value;
            }
            if (declaredKeys.has("enable_pbr") && o.generate_type !== "Geometry" && re.optEnablePbr.checked) {
                o.enable_pbr = true;
            }
            if (declaredKeys.has("face_count")) {
                const fc = parseInt(re.optFaceCount.value, 10);
                if (!Number.isNaN(fc)) o.face_count = fc;
            }
            for (const [key, entry] of dynamicOptionControls.entries()) {
                if (entry.input.disabled) continue;
                const val = readRawOptionValue(key);
                if (val !== null && val !== undefined && val !== "") {
                    o[key] = val;
                }
            }
            return o;
        }
        // Legacy models — mutually exclusive; never emit both (backend D1 guard rejects it).
        if (outputMode === "geometry") return { enable_geometry: true };
        return model && model.supports_pbr ? { enable_pbr: true } : {};
    }

    async function submit() {
        if (isSubmitting || (re.submitBtn && re.submitBtn.disabled)) return;
        const modelId = selectedModelId();
        if (!modelId) {
            showReconstructStatus("Select a model first.", "error");
            return;
        }
        const promptText = re.prompt && typeof re.prompt.value === "string" ? re.prompt.value.trim() : "";
        let payload;
        if (reconstructMode === "t3d") {
            if (!promptText) {
                showReconstructStatus("Enter a prompt for Text to 3D.", "error");
                return;
            }
            payload = {
                model_id: modelId,
                prompt: promptText,
                preprocessing_chain: [],
                options: optionsForMode(),
                estimate_requested: false,
            };
        } else {
            const frontSlot = slots.front;
            if (!frontSlot || !frontSlot.artifact_id) {
                showReconstructStatus("Choose a source image first.", "error");
                return;
            }
            // Enforce the single-source boundary strictly in code (UI-panel state alone isn't enough):
            // secondary slots only leave the builder in MV3D with a multi-view-capable model, so stale
            // MV3D slots never leak into an I3D / single-image submit. I3D therefore sends only front,
            // which the backend accepts as a redundant restatement of source_artifact_id.
            const mvModel = selectedModel();
            const allowSecondary = reconstructMode === "mv3d" && mvModel && mvModel.supports_multi_view;
            const allowedSlotSet = (allowSecondary && mvModel.input && Array.isArray(mvModel.input.view_slots))
                ? new Set(mvModel.input.view_slots.map(s => s.role))
                : null;
            const views = Object.keys(slots)
                .filter(s => slots[s] && slots[s].artifact_id)
                .filter(s => s === "front" || (allowSecondary && (!allowedSlotSet || allowedSlotSet.has(s))))
                .map(s => ({ slot: s, artifact_id: slots[s].artifact_id, role: slots[s].role || "image" }));
            if (reconstructMode === "mv3d" && mvModel && mvModel.input && mvModel.input.min_views && views.length < mvModel.input.min_views) {
                showReconstructStatus(`Select at least ${mvModel.input.min_views} views for multi-view 3D.`, "error");
                return;
            }
            payload = {
                source_artifact_id: frontSlot.artifact_id,
                source_role: frontSlot.role || "image",
                model_id: modelId,
                preprocessing_chain: [],
                options: optionsForMode(),
                views: views,
                estimate_requested: false,
            };
            const promptAllowed = !(mvModel && mvModel.prompt && mvModel.prompt.supported === false);
            if (promptText && promptAllowed) payload.prompt = promptText;
        }
        resetResultForNewRun();
        const myGen = resultViewGen;
        isSubmitting = true;
        activeTrackingCount++;
        try {
            re.submitBtn.disabled = true;
            showReconstructStatus("Submitting reconstruction…", "info");
            const job = await reconstructionBridgeCall("submit_job", payload);
            if (!job || !job.job_id) {
                throw new Error("Reconstruction submit did not return a job id.");
            }
            setQueueFilter("active");   // surface the just-submitted job in the rail
            await loadJobs();
            await poll(job.job_id, myGen);
        } catch (e) {
            if (e && e.details && (e.details.disposition === "unknown" || e.details.disposition === "accepted" || e.details.job_id)) {
                reportUncertainJob(e.details.job_id || null, errorToText(e), e.details.disposition || "unknown");
                loadJobs();
            }
            if (myGen === resultViewGen) {
                showReconstructStatus(errorToText(e), "error");
            }
        } finally {
            activeTrackingCount--;
            isSubmitting = false;
            updateReconstructActionForMode(reconstructMode);
        }
    }

    async function poll(jobId, expectedGen, initialDisposition = "accepted", expectedNavGen) {
        const targetGen = expectedGen === undefined ? resultViewGen : expectedGen;
        const navGen = expectedNavGen === undefined ? viewNavGen : expectedNavGen;
        let currentDisposition = initialDisposition || "accepted";
        activeTrackingCount++;
        try {
            for (let attempt = 0; attempt < POLL_MAX_ATTEMPTS; attempt++) {
                let status;
                try {
                    status = await reconstructionBridgeCall("job_status", { job_id: jobId });
                } catch (err) {
                    if (jobId) reportUncertainJob(jobId, errorToText(err), currentDisposition);
                    throw err;
                }
                currentDisposition = "accepted";
                const job = status.job || status;
                if (targetGen === resultViewGen) {
                    showReconstructStatus(`3D ${job.stage || job.state || "working"} · ${jobId}`, "info");
                }
                if (job.state === "complete") {
                    let result;
                    try {
                        result = await reconstructionBridgeCall("job_result", { job_id: jobId });
                    } catch (err) {
                        if (jobId) reportUncertainJob(jobId, errorToText(err), "accepted");
                        if (targetGen === resultViewGen) showReconstructStatus(errorToText(err), "error");
                        throw err;
                    }
                    if (pendingRecovery && pendingRecovery.jobId === jobId) {
                        hideRecoveryBanner();
                    }
                    loadJobs();   // refresh queue
                    refreshProviderBalance();
                    if (targetGen !== resultViewGen) return;
                    if (result && result.result_kind === "preprocessed_image" && result.result_artifact_id) {
                        if (navGen === viewNavGen) {
                            if (typeof renderStudioGeneratedArtifact === "function") {
                                renderStudioGeneratedArtifact(result.result_artifact_id, [{ role: "image" }], "background_removed", null);
                            }
                            if (typeof switchView === "function") switchView("studio");
                            showReconstructStatus("Background removal complete.", "success");
                        }
                        return;
                    }
                    renderResult(result, targetGen);
                    showReconstructStatus("Reconstruction complete.", "success");
                    return;
                }
                if (job.state === "cancelled") {
                    const localOnly = Boolean(job.error && job.error.details && job.error.details.local_stop_only === true);
                    if (targetGen === resultViewGen) {
                        showReconstructStatus(
                            localOnly ? "Local tracking stopped — provider task may still finish remotely." : "Reconstruction cancelled.",
                            "info");
                    }
                    loadJobs();
                    refreshProviderBalance();
                    return;
                }
                if (TERMINAL_FAIL.has(job.state)) {
                    const recoverable = job.state === "error" && job.error && job.error.details && job.error.details.poll_recoverable === true;
                    if (targetGen === resultViewGen) {
                        showReconstructStatus(
                            recoverable ? "Provider temporarily unavailable — click Resume in queue to check status." : `Reconstruction ${job.state}.`,
                            "error");
                    }
                    loadJobs();
                    refreshProviderBalance();
                    return;
                }
                await delay(POLL_INTERVAL_MS);
            }
            if (jobId) reportUncertainJob(jobId, "polling timed out", "accepted");
            if (targetGen === resultViewGen) {
                showReconstructStatus("Reconstruction polling timed out.", "error");
            }
        } finally {
            activeTrackingCount--;
        }
    }

    function selectedModelId() {
        return re.modelSelect && re.modelSelect.value ? re.modelSelect.value : null;
    }

    function selectedModel() {
        const id = selectedModelId();
        return id ? models.find(x => x.model_id === id) || null : null;
    }

    function buildModelOption(model) {
        const pbr = model.supports_pbr ? "" : " · no PBR";
        return `<option value="${escapeAttr(model.model_id)}">${escapeHtml(shortModelLabel(model.model_id))}${escapeHtml(pbr)}</option>`;
    }

    function updateModelHint() {
        if (!re.modelHint) return;
        const m = selectedModel();
        if (!m) {
            re.modelHint.textContent = "";
            return;
        }
        const parts = [
            m.provider,
            String(m.task || "").replace(/_/g, " "),
            m.supports_pbr ? "PBR" : null,
            m.output_topology && m.output_topology !== "triangle" ? m.output_topology : null,
            m.advisory_cost ? `est. ${m.advisory_cost}` : null,
        ].filter(Boolean);
        re.modelHint.textContent = parts.join(" · ");
    }

    function syncRetopoFaceBounds() {
        const retopoModel = postprocessModels.find(m => m && (m.operation_kind === "retopology" || (Array.isArray(m.pipeline_roles) && m.pipeline_roles.includes("postprocess_retopology"))));
        const faceOpt = retopoModel && Array.isArray(retopoModel.options)
            ? retopoModel.options.find(o => o && o.key === "face_limit")
            : null;
        if (faceOpt) {
            const min = typeof faceOpt.min === "number" ? faceOpt.min : 500;
            const max = typeof faceOpt.max === "number" ? faceOpt.max : 10000;
            retopoFaceRange = { min, max };
            if (re.retopoFaces) {
                re.retopoFaces.min = min;
                re.retopoFaces.max = max;
                if (typeof faceOpt.step === "number") re.retopoFaces.step = faceOpt.step;
                const currentVal = parseInt(re.retopoFaces.value, 10);
                if (!Number.isFinite(currentVal) || currentVal < min || currentVal > max) {
                    re.retopoFaces.value = typeof faceOpt.default === "number" ? faceOpt.default : min;
                }
            }
        }
    }

    async function loadModels() {
        if (modelsLoaded) return;
        try {
            const data = await reconstructionBridgeCall("models", {});
            models = Array.isArray(data.models) ? data.models : [];
            postprocessModels = Array.isArray(data.postprocess_models) ? data.postprocess_models : [];
        } catch (e) {
            models = [];
            postprocessModels = [];
        }
        syncRetopoFaceBounds();
        if (models.length === 0) {
            re.modelSelect.innerHTML = `<option value="" disabled selected>No models available</option>`;
        } else {
            // Default to the first model (like the Video tab); model_id stays explicit + required.
            re.modelSelect.innerHTML = models.map(buildModelOption).join("");
            re.modelSelect.value = models[0].model_id;
        }
        updateModelHint();
        renderModelOptions();
        modelsLoaded = true;
    }

    function fillSlot(slot, artifact, role = null) {
        const effectiveRole = role || "image";
        slots[slot] = {
            artifact_id: artifact.artifact_id,
            role: effectiveRole,
            previewSrc: `/blob/${encodeURIComponent(artifact.artifact_id)}/${encodeURIComponent(effectiveRole)}?ts=${Date.now()}`,
            label: (artifact.metadata && artifact.metadata.prompt) || artifact.kind || artifact.artifact_id,
            kind: artifact.kind,
        };
        renderSlot(slot);
    }

    function clearSlot(slot) { slots[slot] = null; renderSlot(slot); }

    function renderSlot(slot) {
        if (slot === "front") {  // the hero pane reuses the existing source thumb/label
            const v = slots.front;
            if (v) { re.sourceThumb.src = v.previewSrc; re.sourceThumb.classList.remove("hidden"); }
            else { re.sourceThumb.removeAttribute("src"); re.sourceThumb.classList.add("hidden"); }
            re.sourceLabel.textContent = v ? v.label : "No image selected";
            return;
        }
        // secondary slots: query container by [data-slot], set thumb background
        if (!re.mvSlots) return;
        var slotEl = re.mvSlots.querySelector('[data-slot="' + slot + '"]');
        if (!slotEl) return;
        var thumb = slotEl.querySelector(".reconstruct-slot-thumb");
        if (!thumb) return;
        var v = slots[slot];
        thumb.style.backgroundImage = v ? 'url("' + v.previewSrc + '")' : "";
    }

    const RECONSTRUCT_SOURCE_KINDS = ["generated_image", "imported_image", "captured_viewport", "preprocessed_image"];

    async function openReconstructPicker(slot) {
        pickerTargetSlot = slot;
        pickerArtifactsById = {};
        re.pickerGrid.innerHTML = '<div class="gallery-empty"><span>Loading...</span></div>';
        re.pickerModal.classList.remove("hidden");
        // The shared Gallery helper is `bridgeCall`; list_artifacts filters by a
        // SINGLE `kind`, so fan out one call per allowed kind and merge.
        const results = await Promise.all(RECONSTRUCT_SOURCE_KINDS.map(
            k => bridgeCall("list_artifacts", { kind: k, limit: 100 })
                .then(r => ({ ok: true, artifacts: (r && r.artifacts) || [] }))
                .catch(() => ({ ok: false, artifacts: [] }))));
        const artifacts = results.flatMap(r => r.artifacts || []);
        if (artifacts.length === 0) {
            const anyLoaded = results.some(r => r.ok);
            re.pickerGrid.innerHTML = anyLoaded
                ? '<div class="gallery-empty"><span>No images yet</span></div>'
                : '<div class="gallery-empty"><span>Failed to load images</span></div>';
            return;
        }
        artifacts.forEach(a => { pickerArtifactsById[a.artifact_id] = a; });
        re.pickerGrid.innerHTML = artifacts.map(a =>
            `<button class="reconstruct-picker-cell" data-artifact-id="${escapeAttr(a.artifact_id)}"><img src="/blob/${encodeURIComponent(a.artifact_id)}/image" alt="${escapeAttr(a.kind)}"/></button>`).join("");
    }

    function closeReconstructPicker() { re.pickerModal.classList.add("hidden"); pickerTargetSlot = null; }

    // Friendly headline per known warning code. Unknown codes fall back to
    // the backend message verbatim (forward-compatible). Read by CODE, never
    // inferred from asset_roles.
    const WARNING_COPY = {
        result_artifact_missing: {
            severity: "error",
            text: "The reconstruction completed but its package could not be found. The result may be unavailable; try re-running.",
        },
        pbr_unsupported_by_model: {
            severity: "warning",
            text: "Textured output was requested, but this model isn't catalogued as supporting textured/PBR output. The result may have no materials.",
        },
        result_missing_texture: {
            severity: "warning",
            text: "Textured output was expected and this model supports it, but the delivered package contains no material or texture assets.",
        },
    };

    function renderWarnings(warnings) {
        const list = Array.isArray(warnings) ? warnings : [];
        if (list.length === 0) {
            re.resultWarnings.innerHTML = "";
            re.resultWarnings.classList.add("hidden");
            return;
        }
        re.resultWarnings.innerHTML = list.map(w => {
            const known = WARNING_COPY[w.code];
            const severity = known ? known.severity : "warning";
            const headline = known ? known.text : (w.message || w.code || "Unknown warning.");
            const detail = known && w.message
                ? `<span class="reconstruct-warning-detail">${escapeHtml(w.message)}</span>`
                : "";
            return `<li class="reconstruct-warning ${severity}"><span class="reconstruct-warning-code">${escapeHtml(w.code || "warning")}</span>${escapeHtml(headline)}${detail}</li>`;
        }).join("");
        re.resultWarnings.classList.remove("hidden");
    }

    function formatMeshStatsText(stats) {
        if (!stats || typeof stats !== "object") return "";
        const parts = [];
        if (typeof stats.triangles === "number" && stats.triangles > 0) parts.push(`${stats.triangles.toLocaleString()} tris`);
        if (typeof stats.quads === "number" && stats.quads > 0) parts.push(`${stats.quads.toLocaleString()} quads`);
        if (typeof stats.vertices === "number" && stats.vertices > 0) parts.push(`${stats.vertices.toLocaleString()} verts`);
        return parts.join(" · ");
    }

    function formatBytesMb(bytes) {
        if (typeof bytes !== "number" || !Number.isFinite(bytes) || bytes <= 0) return "";
        const mb = bytes / 1000000;
        return `${mb.toFixed(1)} MB`;
    }

    function formatVariantLabel(job) {
        if (!job || typeof job !== "object") return "variant";
        const op = job.operation || (job.result_package && job.result_package.operation) || "";
        const fmt = job.primary_format || "";
        const topo = (job.topology || (job.result_package && job.result_package.topology) || "") === "quad" ? "Quad " : "";
        const sizeStr = formatBytesMb(job.primary_asset_bytes);
        let head;
        if (op === "text_to_model") head = "T3D";
        else if (op === "image_to_model") head = "I3D";
        else if (op === "multiview_to_model") head = "MV3D";
        else if (op === "retopology") head = "Retopo";
        else if (op === "convert") head = fmt ? "" : "Convert";
        else head = op || shortModelLabel(job.model_id) || "variant";

        const fmtPart = fmt
            ? ((fmt === "STL" || fmt === "USDZ") ? `${fmt} (Export)` : `${topo}${fmt}`)
            : "";
        const parts = [];
        if (head) parts.push(head);
        if (fmtPart) parts.push(fmtPart);
        if (sizeStr) parts.push(sizeStr);
        return parts.join(" · ") || shortModelLabel(job.model_id) || "variant";
    }

    function renderVariantStrip(packageId, pkg) {
        if (!re.variantStrip) return;
        const rootId = (pkg && pkg.root_package_id) || packageId;
        if (!rootId) {
            re.variantStrip.innerHTML = "";
            re.variantStrip.classList.add("hidden");
            return;
        }
        const fromJobs = currentJobs.filter(j => {
            if (j.state !== "complete" || !j.result_available) return false;
            const jRoot = j.root_package_id || (j.result_package && j.result_package.root_package_id) || j.result_artifact_id;
            return jRoot === rootId || j.parent_package_id === rootId;
        });
        const cached = galleryFamilyCache.get(rootId) || [];
        const variants = [...fromJobs];
        const seenJobs = new Set(fromJobs.map(j => j.job_id).filter(Boolean));
        const seenPkgs = new Set(fromJobs.map(j => j.result_artifact_id).filter(Boolean));
        for (const c of cached) {
            if (!c || (c.job_id && seenJobs.has(c.job_id)) || (c.result_artifact_id && seenPkgs.has(c.result_artifact_id))) {
                continue;
            }
            variants.push(c);
            if (c.job_id) seenJobs.add(c.job_id);
            if (c.result_artifact_id) seenPkgs.add(c.result_artifact_id);
        }
        if (variants.length <= 1) {
            re.variantStrip.innerHTML = "";
            re.variantStrip.classList.add("hidden");
            return;
        }
        re.variantStrip.innerHTML = variants.map(v => {
            const label = formatVariantLabel(v);
            const active = v.result_artifact_id === packageId;
            return `<button type="button" class="reconstruct-variant-pill${active ? " active" : ""}" data-job-id="${escapeAttr(v.job_id)}" title="${escapeAttr(shortModelLabel(v.model_id) || "")}">${escapeHtml(label)}</button>`;
        }).join("");
        re.variantStrip.classList.remove("hidden");
    }

    function hideViewerFallback() {
        fallbackImgGen++;
        if (re.viewerFallback) re.viewerFallback.classList.add("hidden");
        if (re.viewerFallbackImg) {
            if (typeof re.viewerFallbackImg._rookRetryCleanup === "function") {
                re.viewerFallbackImg._rookRetryCleanup();
            }
            re.viewerFallbackImg.removeAttribute("src");
            re.viewerFallbackImg.classList.add("hidden");
        }
        if (re.viewerFallbackText) re.viewerFallbackText.textContent = "";
        if (re.viewerCanvas) re.viewerCanvas.classList.remove("hidden");
    }

    function showViewerFallback(thumbPkgId, text) {
        if (!re.viewerFallback) return;
        const fbGen = ++fallbackImgGen;
        if (re.viewerCanvas) re.viewerCanvas.classList.add("hidden");
        if (re.viewerFallbackImg) {
            if (typeof re.viewerFallbackImg._rookRetryCleanup === "function") {
                re.viewerFallbackImg._rookRetryCleanup();
            }
            if (thumbPkgId) {
                re.viewerFallbackImg.setAttribute("src", `/blob/${encodeURIComponent(thumbPkgId)}/thumbnail?thumb=512`);
                re.viewerFallbackImg.classList.remove("hidden");
                attachThumbRetry(
                    re.viewerFallbackImg,
                    () => {
                        if (fbGen === fallbackImgGen && re.viewerFallbackImg) {
                            re.viewerFallbackImg.classList.add("hidden");
                        }
                    },
                    () => fbGen === fallbackImgGen);
            } else {
                re.viewerFallbackImg.removeAttribute("src");
                re.viewerFallbackImg.classList.add("hidden");
            }
        }
        if (re.viewerFallbackText) re.viewerFallbackText.textContent = text || "";
        re.viewerFallback.classList.remove("hidden");
    }

    async function loadViewerForPackage(packageId, pkg, expectedGen) {
        const targetGen = expectedGen === undefined ? resultViewGen : expectedGen;
        if (!re.viewerWrap || !re.viewerCanvas) return;
        const thumbPkgId = (pkg && (pkg.thumbnail_artifact_id || pkg.root_package_id || pkg.parent_package_id)) || packageId;
        const viewerApi = typeof window !== "undefined" ? window.RookReconstructViewer : null;
        if (!viewerApi || typeof viewerApi.createInspector !== "function") {
            showViewerFallback(thumbPkgId, "3D preview unavailable in this environment.");
            if (re.viewerStatus && targetGen === resultViewGen) {
                re.viewerStatus.textContent = "3D preview unavailable in this environment.";
                re.viewerStatus.classList.remove("hidden");
            }
            return;
        }
        const pkgWithId = Object.assign({ artifact_id: packageId }, pkg || {});
        const role = viewerApi.selectPreviewRole(pkgWithId);
        const check = viewerApi.canAutoPreview(pkgWithId, role);
        if (!check.ok) {
            if (inspector) inspector.clearModel();
            const sizeLabel = formatBytesMb(check.bytes);
            const fallbackMsg = check.reason === "exceeds_50mb_limit"
                ? `Preview skipped (${sizeLabel || "over 50 MB"} exceeds 50 MB browser preview limit). You can still import into Rhino or choose a lighter variant below.`
                : "Preview skipped (export-only or non-previewable format). Select a previewable variant below.";
            showViewerFallback(thumbPkgId, fallbackMsg);
            if (re.viewerStatus && targetGen === resultViewGen) {
                re.viewerStatus.textContent = fallbackMsg;
                re.viewerStatus.classList.remove("hidden");
            }
            return;
        }
        hideViewerFallback();
        if (!inspector) {
            inspector = viewerApi.createInspector(re.viewerCanvas, {
                onStats: (liveStats) => {
                    if (re.viewerStats && (!currentResultPackage || !currentResultPackage.mesh_stats)) {
                        const text = formatMeshStatsText(liveStats);
                        re.viewerStats.textContent = text;
                        re.viewerStats.classList.toggle("hidden", !text);
                    }
                },
            });
            if (typeof inspector.setActive === "function") {
                inspector.setActive(typeof currentView === "undefined" || currentView === "reconstruct");
            }
        }
        if (re.viewerStatus && targetGen === resultViewGen) {
            re.viewerStatus.textContent = "Loading 3D preview…";
            re.viewerStatus.classList.remove("hidden");
        }
        try {
            const loaded = await inspector.loadPackage(pkgWithId);
            if (targetGen !== resultViewGen) return;
            if (re.viewerStatus) {
                if (loaded && loaded.loaded) {
                    re.viewerStatus.textContent = "";
                    re.viewerStatus.classList.add("hidden");
                } else {
                    re.viewerStatus.textContent = `Preview unavailable (${(loaded && loaded.reason) || "error"}).`;
                    re.viewerStatus.classList.remove("hidden");
                }
            }
        } catch (err) {
            if (targetGen !== resultViewGen) return;
            if (re.viewerStatus) {
                re.viewerStatus.textContent = `Preview failed to load: ${errorToText(err)}`;
                re.viewerStatus.classList.remove("hidden");
            }
        }
    }

    function renderResult(result, expectedGen) {
        const myGen = expectedGen !== undefined ? expectedGen : ++resultViewGen;
        resultViewGen = myGen;
        const isPackage = Boolean(result && result.result_kind !== "preprocessed_image" && result.package);
        const pkg = isPackage ? result.package : {};
        const packageId = isPackage ? (result.result_artifact_id || "") : "";
        const roles = Array.isArray(pkg.asset_roles) ? pkg.asset_roles : [];
        const preferred = pkg.preferred_asset_role || "";
        currentResultPackage = isPackage ? Object.assign({ artifact_id: packageId }, pkg) : null;

        if (inspector) inspector.clearModel();

        const thumbPkgId = pkg.thumbnail_artifact_id || pkg.root_package_id || pkg.parent_package_id || packageId;
        if (thumbPkgId && result.result_available) {
            re.resultThumb.src = `/blob/${encodeURIComponent(thumbPkgId)}/thumbnail?ts=${Date.now()}`;
            re.resultThumb.classList.remove("hidden");
        } else {
            re.resultThumb.removeAttribute("src");
            re.resultThumb.classList.add("hidden");
        }
        re.resultThumb.onerror = () => re.resultThumb.classList.add("hidden");

        const resolvedRole = pkg.resolved_import_role || "";
        const exportOnly = !!(roles.includes("model_stl") || roles.includes("model_usdz")) && !resolvedRole;
        re.resultMeta.innerHTML = [
            `<div class="reconstruct-result-id">Package ${escapeHtml(packageId || "—")}</div>`,
            roles.length
                ? `<div class="reconstruct-result-roles">Available assets: ${escapeHtml(roles.join(", "))}</div>`
                : "",
            preferred
                ? `<div class="reconstruct-result-preferred">Catalog preferred: ${escapeHtml(preferred)}</div>`
                : "",
            resolvedRole
                ? `<div class="reconstruct-result-resolved">Import will use: ${escapeHtml(resolvedRole)}</div>`
                : `<div class="reconstruct-result-resolved unavailable">${exportOnly ? "Export-only format (STL/USDZ) — cannot import into Rhino" : "Import unavailable: no importable model asset"}</div>`,
        ].join("");

        renderWarnings(result ? result.warnings : []);
        renderVariantStrip(packageId, pkg);

        if (re.viewerStats) {
            const statsText = formatMeshStatsText(pkg.mesh_stats);
            re.viewerStats.textContent = statsText;
            re.viewerStats.classList.toggle("hidden", !statsText);
        }

        if (re.importMode) {
            const quadStats = pkg.mesh_stats && pkg.mesh_stats.quads > 0 && !(pkg.mesh_stats.triangles > pkg.mesh_stats.quads);
            re.importMode.value = (pkg.topology === "quad" || quadStats) ? "subd" : "mesh";
        }
        const canPostprocess = !!(isPackage && packageId && result.result_available && !inFlightPostprocess.has(packageId));
        if (re.retopoBtn) re.retopoBtn.disabled = !canPostprocess;
        if (re.convertBtn) re.convertBtn.disabled = !canPostprocess;
        if (re.postprocessStatus) re.postprocessStatus.textContent = "";
        if (re.repairBtn) re.repairBtn.classList.toggle("hidden", !(packageId && getActiveRepairReceipt(packageId)));

        // Import is possible only when the package is available AND the resolver names a role.
        // Recomputed every render, so a later valid result re-enables a button left disabled by a
        // prior null result (unless this package still has an in-flight import).
        const importable = !!(isPackage && packageId && result.result_available && resolvedRole);
        currentPackageId = packageId || null;
        currentResultAvailable = importable;
        syncImportButtonState();
        re.importBtn.title = exportOnly ? "STL/USDZ are export-only packages." : "";
        setImportStatus("", "");

        re.resultPanel.classList.remove("hidden");
        if (canPostprocess) {
            loadViewerForPackage(packageId, pkg, myGen);
        }
    }

    function setImportStatus(message, type) {
        if (!re.importStatus) return;
        re.importStatus.textContent = message || "";
        re.importStatus.className = `reconstruct-import-status ${type || ""}`;
    }

    function resetResultForNewRun() {
        // Hide stale package metadata + import state while a new job runs.
        resultViewGen++;
        currentPackageId = null;
        currentResultAvailable = false;
        currentResultPackage = null;
        if (re.repairBtn) re.repairBtn.classList.add("hidden");
        hideViewerFallback();
        if (inspector) inspector.clearModel();
        if (re.importBtn) {
            re.importBtn.disabled = true;
            re.importBtn.textContent = "Import to Rhino";
        }
        if (re.retopoBtn) re.retopoBtn.disabled = true;
        if (re.convertBtn) re.convertBtn.disabled = true;
        setImportStatus("", "");
        if (re.resultPanel) re.resultPanel.classList.add("hidden");
    }

    async function runPostprocess(operation, options) {
        const srcPkgId = currentPackageId;
        if (!srcPkgId || inFlightPostprocess.has(srcPkgId)) return;
        const myGen = ++resultViewGen;
        activeTrackingCount++;
        inFlightPostprocess.add(srcPkgId);
        try {
            if (re.retopoBtn) re.retopoBtn.disabled = true;
            if (re.convertBtn) re.convertBtn.disabled = true;
            if (re.postprocessStatus) re.postprocessStatus.textContent = `Submitting ${operation}…`;
            const job = await reconstructionBridgeCall("postprocess_job", {
                source_package_id: srcPkgId,
                operation,
                options: options || {},
            });
            if (!job || !job.job_id) throw new Error("Post-process job did not return a job_id.");
            setQueueFilter("active");
            await loadJobs();
            await poll(job.job_id, myGen);
        } catch (e) {
            if (e && e.details && (e.details.disposition === "unknown" || e.details.disposition === "accepted" || e.details.job_id)) {
                reportUncertainJob(e.details.job_id || null, errorToText(e), e.details.disposition || "unknown");
                loadJobs();
            }
            if (re.postprocessStatus) re.postprocessStatus.textContent = errorToText(e);
        } finally {
            inFlightPostprocess.delete(srcPkgId);
            activeTrackingCount--;
            const ok = !!(currentPackageId && currentResultPackage && !inFlightPostprocess.has(currentPackageId));
            if (re.retopoBtn) re.retopoBtn.disabled = !ok;
            if (re.convertBtn) re.convertBtn.disabled = !ok;
        }
    }

    function getActiveRepairReceipt(pkgId) {
        if (!pkgId) return null;
        const inner = pendingRepairsByPackage.get(pkgId);
        if (!inner || inner.size === 0) return null;
        let last = null;
        for (const r of inner.values()) last = r;
        return last;
    }

    function saveRepairReceipt(pkgId, receipt) {
        if (!pkgId || !receipt || !receipt.importId) return;
        let inner = pendingRepairsByPackage.get(pkgId);
        if (!inner) {
            inner = new Map();
            pendingRepairsByPackage.set(pkgId, inner);
        }
        inner.set(receipt.importId, receipt);
    }

    function deleteRepairReceipt(pkgId, importId) {
        if (!pkgId || !importId) return;
        const inner = pendingRepairsByPackage.get(pkgId);
        if (!inner) return;
        inner.delete(importId);
        if (inner.size === 0) pendingRepairsByPackage.delete(pkgId);
    }

    function rotateRepairReceipt(pkgId, failedImportId) {
        if (!pkgId || !failedImportId) return;
        const inner = pendingRepairsByPackage.get(pkgId);
        if (!inner || inner.size <= 1 || !inner.has(failedImportId)) return;
        const failed = inner.get(failedImportId);
        const others = [];
        for (const [k, v] of inner.entries()) {
            if (k !== failedImportId) others.push([k, v]);
        }
        inner.clear();
        // Put the failed one first (oldest) and others after it so getActiveRepairReceipt() picks the next receipt.
        inner.set(failedImportId, failed);
        for (const [k, v] of others) inner.set(k, v);
    }

    function syncImportButtonState() {
        if (!re.importBtn) return;
        const busy = Boolean(currentPackageId && inFlightImports.has(currentPackageId));
        re.importBtn.disabled = !currentResultAvailable || busy;
        re.importBtn.textContent = busy ? "Importing…" : "Import to Rhino";
    }

    async function repairProvenance() {
        const receipt = getActiveRepairReceipt(currentPackageId);
        if (!receipt || !receipt.packageId || !receipt.importId || !Array.isArray(receipt.repairImportedIds)) return;
        try {
            if (re.repairBtn) re.repairBtn.disabled = true;
            const req = {
                package_id: receipt.packageId,
                import_id: receipt.importId,
                repair_imported_ids: receipt.repairImportedIds,
            };
            if (receipt.targetLayer) req.targetLayer = receipt.targetLayer;
            if (receipt.assetRole) req.assetRole = receipt.assetRole;
            if (receipt.importMode) req.import_mode = receipt.importMode;
            if (receipt.importModeApplied) req.import_mode_applied = receipt.importModeApplied;
            if (receipt.jobId) req.job_id = receipt.jobId;
            if (receipt.path) req.path = receipt.path;
            if (receipt.sourcePath) req.source_path = receipt.sourcePath;
            if (receipt.appliedTransform) req.applied_transform = receipt.appliedTransform;
            if (receipt.warnings) req.warnings = receipt.warnings;
            const data = await reconstructionBridgeCall("import_package", req);
            const ids = Array.isArray(data && data.imported_ids) ? data.imported_ids : [];
            setImportStatus(`Provenance repaired for ${ids.length} object(s).`, "success");
            deleteRepairReceipt(receipt.packageId, receipt.importId);
            if (re.repairBtn && currentPackageId === receipt.packageId) {
                re.repairBtn.classList.toggle("hidden", !getActiveRepairReceipt(receipt.packageId));
            }
        } catch (e) {
            rotateRepairReceipt(receipt.packageId, receipt.importId);
            setImportStatus(errorToText(e), "error");
        } finally {
            if (re.repairBtn) re.repairBtn.disabled = false;
        }
    }

    async function importPackage() {
        // Match the UI state invariant: never import an unavailable/unimportable result, even if the
        // call somehow fires while the button is disabled or already running for this package.
        const pkgId = currentPackageId;
        if (!pkgId || !currentResultAvailable || inFlightImports.has(pkgId)) return;
        const req = { package_id: pkgId };
        if (re.importMode && re.importMode.value) req.import_mode = re.importMode.value;
        if (re.importTargetSize && re.importTargetSize.value) {
            const n = Number(re.importTargetSize.value);
            if (Number.isFinite(n) && n > 0) req.target_size = n;
        }
        if (re.importSizeAxis && re.importSizeAxis.value) req.size_axis = re.importSizeAxis.value;
        if (re.importGrounding && re.importGrounding.value) req.grounding = re.importGrounding.value;
        if (re.importLayer && re.importLayer.value && re.importLayer.value.trim()) req.targetLayer = re.importLayer.value.trim();

        inFlightImports.add(pkgId);
        syncImportButtonState();
        setImportStatus("", "");
        try {
            const data = await reconstructionBridgeCall("import_package", req);
            const ids = Array.isArray(data && data.imported_ids) ? data.imported_ids : [];
            const role = (data && data.asset_role) || "model";
            const modeApplied = (data && data.import_mode_applied) || "mesh";
            const n = ids.length;
            if (currentPackageId === pkgId) {
                setImportStatus(`Imported ${n} object${n === 1 ? "" : "s"} (${role}, ${modeApplied})`, "success");
            }
        } catch (e) {
            if (e && (e.code === "association_failed" || e.code === "import_history_failed")
                && e.details && Array.isArray(e.details.imported_ids) && e.details.import_id) {
                saveRepairReceipt(pkgId, {
                    packageId: pkgId,
                    importId: e.details.import_id,
                    repairImportedIds: e.details.imported_ids,
                    targetLayer: req.targetLayer,
                    assetRole: e.details.asset_role || req.assetRole,
                    importMode: req.import_mode,
                    importModeApplied: e.details.import_mode_applied,
                    jobId: e.details.job_id,
                    path: e.details.path,
                    sourcePath: e.details.source_path,
                    appliedTransform: e.details.applied_transform,
                    warnings: e.details.warnings,
                });
                if (re.repairBtn && currentPackageId === pkgId) re.repairBtn.classList.remove("hidden");
            }
            if (currentPackageId === pkgId) {
                // Route through the existing structured-error path (field: message) — no new formatter.
                setImportStatus(errorToText(e), "error");
            }
        } finally {
            inFlightImports.delete(pkgId);
            syncImportButtonState();
        }
    }

    async function loadJobs() {
        try {
            const data = await reconstructionBridgeCall("list_jobs", {});
            currentJobs = Array.isArray(data.jobs) ? data.jobs : [];
        } catch (e) {
            currentJobs = [];
            re.jobsList.innerHTML =
                `<div class="reconstruct-queue-empty"><p>${escapeHtml(errorToText(e))}</p></div>`;
            updateFilterCounts([]);
            // Don't leave a stale "Showing N …" line above an error list.
            if (re.queueFilterSummary) {
                re.queueFilterSummary.textContent = "";
                re.queueFilterSummary.classList.add("hidden");
            }
            return;
        }
        renderQueue();
        if (currentPackageId && currentResultPackage) {
            renderVariantStrip(currentPackageId, currentResultPackage);
        }
    }

    function setQueueFilter(filter) {
        if (!QUEUE_FILTERS.includes(filter)) return;
        queueFilter = filter;
        if (re.queueFilters) {
            re.queueFilters.querySelectorAll(".reconstruct-queue-filter").forEach(btn => {
                const on = btn.dataset.queueFilter === filter;
                btn.classList.toggle("active", on);
                btn.setAttribute("aria-pressed", String(on));
            });
        }
        renderQueue();
    }

    function inBucket(job, filter) {
        switch (filter) {
            case "active": return ACTIVE_STATES.has(job.state);
            case "complete": return job.state === "complete";
            case "failed": return FAILED_STATES.has(job.state);
            default: return true;   // "all"
        }
    }

    function updateFilterCounts(jobs) {
        if (!re.queueFilters) return;
        re.queueFilters.querySelectorAll(".reconstruct-queue-filter").forEach(btn => {
            const f = btn.dataset.queueFilter;
            const countEl = btn.querySelector(".reconstruct-queue-filter-count");
            if (countEl) countEl.textContent = String(jobs.filter(j => inBucket(j, f)).length);
        });
    }

    function renderQueueFilterSummary(visibleCount) {
        if (!re.queueFilterSummary) return;
        const noun = queueFilter === "all" ? "job" : queueFilter;
        re.queueFilterSummary.textContent =
            `Showing ${visibleCount} ${noun}${queueFilter === "all" && visibleCount !== 1 ? "s" : ""}`;
        re.queueFilterSummary.classList.remove("hidden");
    }

    function shortModelLabel(modelId) {
        if (!modelId) return "";
        // Pinned data source: j.model_id. Drop the provider prefix for a readable label.
        const parts = String(modelId).split("/");
        return parts.length > 1 ? parts.slice(1).join("/") : modelId;
    }

    function renderQueue() {
        updateFilterCounts(currentJobs);
        const visible = currentJobs.filter(j => inBucket(j, queueFilter));
        renderQueueFilterSummary(visible.length);
        if (visible.length === 0) {
            re.jobsList.innerHTML =
                `<div class="reconstruct-queue-empty"><span>No jobs</span><p>Nothing ${queueFilter === "all" ? "in the queue" : queueFilter} yet.</p></div>`;
            return;
        }
        re.jobsList.innerHTML = visible.map(j => {
            const cancelable = j.state === "queued" || j.state === "running";
            const canceling = j.state === "cancellation_requested";
            const openable = j.state === "complete" && j.result_available;
            const recoverable = j.state === "error" && j.error && j.error.details && j.error.details.poll_recoverable === true;
            const summaryLabel = formatVariantLabel(j);
            const subtitle = [shortModelLabel(j.model_id), summaryLabel !== shortModelLabel(j.model_id) ? summaryLabel : "", (!openable && j.stage) ? j.stage : ""].filter(Boolean).join(" · ");
            const errMsg = j.error && j.error.message ? j.error.message : "";
            const thumbPkgId = j.thumbnail_artifact_id !== undefined
                ? (j.thumbnail_artifact_id || "")
                : (j.result_kind !== "preprocessed_image" ? (j.result_artifact_id || "") : "");
            const thumbHtml = (openable && thumbPkgId)
                ? `<img class="reconstruct-queue-thumb" src="/blob/${encodeURIComponent(thumbPkgId)}/thumbnail?thumb=128" loading="lazy" alt="">`
                : "";
            const actions = [];
            if (cancelable) {
                actions.push(`<button class="btn btn-secondary reconstruct-queue-cancel" data-id="${escapeAttr(j.job_id)}">Cancel</button>`);
            } else if (canceling) {
                actions.push(`<span class="reconstruct-queue-canceling">Canceling…</span>`);
            }
            if (recoverable) {
                actions.push(`<button class="btn btn-secondary reconstruct-queue-resume" data-id="${escapeAttr(j.job_id)}">Resume</button>`);
            }
            if (openable) {
                actions.push(`<button class="btn btn-primary reconstruct-queue-open" data-id="${escapeAttr(j.job_id)}">Open</button>`);
            }
            return `
                <div class="reconstruct-queue-row state-${escapeAttr(j.state)}${openable ? " is-openable" : ""}" data-job-id="${escapeAttr(j.job_id)}">
                    <div class="reconstruct-queue-row-content">
                        ${thumbHtml}
                        <div class="reconstruct-queue-row-main">
                            <div class="reconstruct-queue-row-state">${escapeHtml(j.state || "")}</div>
                            <span class="reconstruct-queue-row-id" title="${escapeAttr(j.job_id)}">${escapeHtml((j.job_id || "").slice(0, 8))}</span>
                            <div class="reconstruct-queue-row-summary">${escapeHtml(subtitle)}</div>
                            ${errMsg ? `<div class="reconstruct-queue-row-error" title="${escapeAttr(errMsg)}">${escapeHtml(errMsg)}</div>` : ""}
                        </div>
                    </div>
                    <div class="reconstruct-queue-row-actions">${actions.join("")}</div>
                </div>`;
        }).join("");
        re.jobsList.querySelectorAll(".reconstruct-queue-thumb").forEach(img => {
            attachThumbRetry(img, () => img.classList.add("hidden"));
        });
    }

    function restoreCancelButton(button) {
        if (!button) return;
        button.disabled = false;
        button.textContent = "Cancel";
    }

    async function cancelQueueJob(jobId, button) {
        if (!jobId) { restoreCancelButton(button); return; }
        const matched = currentJobs.find(j => j && j.job_id === jobId);
        const isTripo = matched && matched.provider === "tripo";
        const confirmPrompt = isTripo
            ? "Stop monitoring this Tripo job? Remote provider tasks cannot be stopped and may still consume credits."
            : "Cancel this job?";
        if (!window.confirm(confirmPrompt)) {   // parity with Video tab
            restoreCancelButton(button);             // declined — re-enable the button
            return;
        }
        try {
            const res = await reconstructionBridgeCall("cancel_job", { job_id: jobId });
            const returnedState = res && typeof res.state === "string" ? res.state : "";
            if (res && res.local_stop_only === true) {
                showReconstructStatus("Local tracking stopped — provider task may still finish remotely.", "info");
            } else if (returnedState === "cancellation_requested") {
                showReconstructStatus("Cancellation requested — provider task may still be finishing. Check queue status to confirm.", "info");
            } else if (returnedState === "complete") {
                showReconstructStatus("Reconstruction already completed before cancellation took effect.", "success");
            } else if (returnedState === "cancelled") {
                showReconstructStatus("Reconstruction cancelled.", "info");
            } else if (returnedState) {
                showReconstructStatus(`Cancellation response: ${returnedState}.`, "info");
            } else {
                showReconstructStatus("Cancellation request sent.", "info");
            }
            // No optimistic removal — the authoritative state surfaces on refresh,
            // which re-renders the row set (replacing this button).
            await loadJobs();
        } catch (e) {
            restoreCancelButton(button);             // failed — re-enable so the user can retry
            showReconstructStatus(`Cancel failed: ${errorToText(e)}`, "error");
        }
    }

    async function openJobResult(jobId) {
        const myGen = ++resultViewGen;
        const navGen = viewNavGen;
        try {
            showReconstructStatus(`Loading package for ${jobId}…`, "info");
            const result = await reconstructionBridgeCall("job_result", { job_id: jobId });
            if (myGen !== resultViewGen) return;
            if (result && result.result_kind === "preprocessed_image" && result.result_artifact_id) {
                if (navGen === viewNavGen) {
                    if (typeof renderStudioGeneratedArtifact === "function") {
                        renderStudioGeneratedArtifact(result.result_artifact_id, [{ role: "image" }], "background_removed", null);
                    }
                    if (typeof switchView === "function") switchView("studio");
                    showReconstructStatus("Background removal complete.", "success");
                }
                return;
            }
            renderResult(result, myGen);
            showReconstructStatus("Package loaded.", "success");
        } catch (e) {
            if (myGen !== resultViewGen) return;
            showReconstructStatus(errorToText(e), "error");
        }
    }

    // Source handoff from the Gallery "Send to 3D" shortcut: preselect the
    // chosen image artifact and navigate to this view. Single source path.
    function presetSource(artifact, role = null) {
        if (!artifact) return;
        if (reconstructMode === "t3d") setReconstructMode("i3d"); // no-mode/T3D → I3D; MV3D stays
        fillSlot("front", artifact, role);   // ALWAYS lands in the large pane
        switchView("reconstruct");
    }

    async function openPackageFromGallery(packageId, jobId = null, familyEntries = null) {
        if (!packageId && !jobId) return;
        if (Array.isArray(familyEntries) && familyEntries.length > 0) {
            const rootKey = familyEntries[0].root_package_id || packageId;
            if (rootKey) galleryFamilyCache.set(rootKey, familyEntries);
            if (packageId) galleryFamilyCache.set(packageId, familyEntries);
        }
        pendingGalleryOpen = true;
        pendingQueueFilterOverride = "complete";
        if (typeof switchView === "function" && currentView !== "reconstruct") {
            switchView("reconstruct");
        } else {
            setQueueFilter("complete");
        }
        try {
            const jobsLoad = !currentJobs.length ? loadJobs() : Promise.resolve();
            if (jobId) {
                await openJobResult(jobId);
                await jobsLoad;
                return;
            }
            await jobsLoad;
            const findMatch = () => currentJobs.find(j => packageId && j.result_artifact_id === packageId);
            let match = findMatch();
            if (!match) {
                await loadJobs();
                match = findMatch();
            }
            if (match && match.job_id) {
                await openJobResult(match.job_id);
            }
        } finally {
            pendingGalleryOpen = false;
        }
    }

    return { cacheEls, wireEvents, onEnter, onLeave, presetSource, reportUncertainJob, inspectRecoveredJob, openPackageFromGallery };
})();

