const assert = require("node:assert/strict");
const fs = require("node:fs");
const path = require("node:path");
const vm = require("node:vm");
const test = require("node:test");

const resourcesDir = path.resolve(__dirname, "../../../Rook/UI/Vision/Resources");

class DomElement {
    constructor(tag = "div") {
        this.tagName = tag.toUpperCase();
        this.value = "";
        this.textContent = "";
        this.checked = false;
        this.disabled = false;
        this.hidden = false;
        this.children = [];
        this.dataset = {};
        this.handlers = {};
        this.attributes = {};
        this.style = { setProperty() {} };
        this._classes = new Set();
        this.classList = {
            add: (...names) => names.forEach(n => this._classes.add(n)),
            remove: (...names) => names.forEach(n => this._classes.delete(n)),
            contains: n => this._classes.has(n),
            toggle: (n, on) => {
                if (on === undefined) {
                    if (this._classes.has(n)) { this._classes.delete(n); return false; }
                    this._classes.add(n); return true;
                }
                if (on) this._classes.add(n); else this._classes.delete(n);
                return !!on;
            },
        };
    }

    appendChild(child) {
        this.children.push(child);
        child.parentNode = this;
        if (this.tagName === "SELECT" && this.children.length === 1 && !this.value) {
            this.value = child.value;
        }
        return child;
    }

    replaceChildren(...nodes) {
        this.children = [];
        nodes.forEach(n => this.appendChild(n));
    }

    addEventListener(name, fn) {
        (this.handlers[name] ||= []).push(fn);
    }

    removeEventListener(name, fn) {
        this.handlers[name] = (this.handlers[name] || []).filter(f => f !== fn);
    }

    async fire(name, extraEvent = {}) {
        const event = { target: this, ...extraEvent };
        for (const fn of [...(this.handlers[name] || [])]) {
            await fn(event);
        }
    }

    setAttribute(k, v) { this.attributes[k] = String(v); }
    getAttribute(k) { return this.attributes[k] !== undefined ? this.attributes[k] : (k === "src" ? (this.src ?? null) : null); }
    removeAttribute(k) { delete this.attributes[k]; if (k === "src") delete this.src; }
    get options() { return this.children; }

    querySelector(selector) {
        const all = this.querySelectorAll(selector);
        if (all.length > 0) return all[0];
        if (!this._fallbackQueries) this._fallbackQueries = new Map();
        if (!this._fallbackQueries.has(selector)) {
            this._fallbackQueries.set(selector, new DomElement());
        }
        return this._fallbackQueries.get(selector);
    }

    querySelectorAll(selector) {
        const matches = [];
        const walk = (node) => {
            for (const c of node.children) {
                if (selector.startsWith(".") && c._classes.has(selector.slice(1))) {
                    matches.push(c);
                } else if (selector === "[data-slot]" && c.dataset && c.dataset.slot) {
                    matches.push(c);
                }
                walk(c);
            }
        };
        walk(this);
        return matches;
    }

    closest(selector) {
        if (!selector) return this;
        let cur = this;
        while (cur) {
            if (selector.startsWith(".") && cur._classes && cur._classes.has(selector.slice(1))) {
                return cur;
            }
            cur = cur.parentNode;
        }
        return null;
    }

    set innerHTML(v) {
        this._html = v;
        this.children = [];
        if (this.tagName === "SELECT") this.value = "";
        for (const m of String(v).matchAll(/<option value="([^"]*)"[^>]*>(.*?)<\/option>/g)) {
            const opt = new DomElement("option");
            opt.value = m[1];
            opt.textContent = m[2];
            this.appendChild(opt);
        }
    }

    get innerHTML() { return this._html || ""; }
}

function createReconstructHarness(responses = {}) {
    const nodes = new Map();
    const get = (id) => {
        if (!nodes.has(id)) nodes.set(id, new DomElement());
        return nodes.get(id);
    };

    // Pre-populate SELECT elements and segmented mode buttons expected by wireEvents()
    for (const selectId of [
        "reconstruct-model-select",
        "reconstruct-opt-generate-type",
        "reconstruct-import-mode",
        "reconstruct-import-size-axis",
        "reconstruct-import-grounding",
        "reconstruct-convert-format",
    ]) {
        nodes.set(selectId, new DomElement("select"));
    }

    const modeRadios = get("reconstruct-mode-radios");
    for (const mode of ["i3d", "mv3d", "t3d"]) {
        const btn = new DomElement("button");
        btn.classList.add("seg-btn");
        if (mode === "i3d") btn.classList.add("active");
        btn.dataset.mode = mode;
        modeRadios.appendChild(btn);
    }

    const calls = [];
    const defaultResponse = (domain, args) => {
        const op = args.op;
        if (op === "models") {
            return {
                success: true,
                data: {
                    models: [
                        {
                            model_id: "tripo/v3.0-i3d",
                            provider: "tripo",
                            display_name: "Tripo v3.0 I3D",
                            supports_multi_view: false,
                            input: { mode: "single_image", text_only: false },
                            options: [
                                { key: "quad", kind: "boolean", label: "Quad Mesh", default: false },
                                { key: "face_limit", kind: "integer", label: "Face Limit", default: 10000, min: 1000, max: 50000 },
                                { key: "pbr", kind: "boolean", label: "PBR", default: true, ignored_when: { key: "quad", equals: true } },
                            ],
                        },
                        {
                            model_id: "tripo/v3.0-t3d",
                            provider: "tripo",
                            display_name: "Tripo v3.0 T3D",
                            supports_multi_view: false,
                            input: { mode: "text_only", text_only: true },
                            options: [
                                { key: "quad", kind: "boolean", label: "Quad Mesh", default: false },
                                { key: "face_limit", kind: "integer", label: "Face Limit", default: 10000, min: 1000, max: 50000 },
                                { key: "pbr", kind: "boolean", label: "PBR", default: true, ignored_when: { key: "quad", equals: true } },
                            ],
                        },
                    ],
                },
            };
        }
        if (op === "provider_balance") {
            return { success: true, data: { available: true, balance: 109.80, unit: "credits" } };
        }
        if (op === "list_jobs") {
            return { success: true, data: { jobs: [] } };
        }
        if (op === "list_artifacts") {
            return { success: true, data: { artifacts: [] } };
        }
        return { success: true, data: {} };
    };

    const win = {
        confirm: () => true,
        rookBridge: {
            async invoke(domain, args) {
                calls.push({ domain, args: JSON.parse(JSON.stringify(args)) });
                if (responses[args.op]) {
                    return await responses[args.op](args, domain);
                }
                return defaultResponse(domain, args);
            },
        },
    };
    const doc = {
        createElement: (tag) => new DomElement(tag),
        addEventListener() {},
        getElementById: get,
        querySelector: (sel) => get(`__qs_${sel}`),
        querySelectorAll: () => [],
    };
    const context = vm.createContext({
        console,
        URL,
        Element: DomElement,
        setTimeout: () => 1,
        clearTimeout() {},
        document: doc,
        window: win,
    });
    win.document = doc;
    context.self = context;

    const viewerPath = path.join(resourcesDir, "reconstruct-viewer.js");
    vm.runInContext(fs.readFileSync(viewerPath, "utf8"), context);

    const controlsPath = path.join(resourcesDir, "model-controls.js");
    if (fs.existsSync(controlsPath)) {
        vm.runInContext(fs.readFileSync(controlsPath, "utf8"), context);
    }

    const appPath = path.join(resourcesDir, "app.js");
    vm.runInContext(fs.readFileSync(appPath, "utf8"), context);

    const run = (code) => vm.runInContext(code, context);
    run("Reconstruct.cacheEls(); Reconstruct.wireEvents();");
    return { context, win, doc, get, calls, run };
}

test("vendor rook-three-bundle.min.js loads offline without ESM imports and exports loaders", () => {
    const bundlePath = path.join(resourcesDir, "vendor", "rook-three-bundle.min.js");
    const source = fs.readFileSync(bundlePath, "utf8");
    assert.ok(source.length > 100000, "Bundle should contain minified Three.js payload");
    assert.equal(/\bimport\s+[\w*{]/.test(source), false, "Bundle must not contain bare ESM imports");
    assert.equal(/\bexport\s+(default|const|function|class|\{)/.test(source), false, "Bundle must not contain ESM exports");

    const sandbox = { window: {}, self: null, console };
    sandbox.self = sandbox.window;
    sandbox.window.window = sandbox.window;
    vm.runInNewContext(source, sandbox);

    const rt = sandbox.window.RookThree;
    assert.ok(rt, "window.RookThree must be defined");
    assert.ok(rt.THREE && typeof rt.THREE.WebGLRenderer === "function");
    assert.equal(typeof rt.OrbitControls, "function");
    assert.equal(typeof rt.GLTFLoader, "function");
    assert.equal(typeof rt.FBXLoader, "function");
    assert.equal(typeof rt.OBJLoader, "function");
    assert.equal(typeof rt.MTLLoader, "function");
});

test("reconstruct-viewer helpers enforce 50MB cap and confine package asset URLs", () => {
    const context = vm.createContext({ window: {}, console });
    const viewerSrc = fs.readFileSync(path.join(resourcesDir, "reconstruct-viewer.js"), "utf8");
    vm.runInContext(viewerSrc, context);
    const v = context.window.RookReconstructViewer;

    assert.equal(v.MAX_AUTO_PREVIEW_BYTES, 50000000);
    assert.equal(v.selectPreviewRole({ asset_roles: ["model_stl", "model_fbx", "model_glb"] }), "model_glb");
    assert.equal(v.selectPreviewRole({ asset_roles: ["model_stl", "model_obj"] }), "model_obj");
    assert.equal(v.selectPreviewRole({ asset_roles: ["model_stl"] }), null);

    assert.deepEqual(
        JSON.parse(JSON.stringify(v.canAutoPreview({ asset_sizes: { model_glb: 50000000 } }, "model_glb"))),
        { ok: true, bytes: 50000000, reason: null }
    );
    assert.equal(
        v.canAutoPreview({ asset_sizes: { model_glb: 50000001 } }, "model_glb").reason,
        "exceeds_50mb_limit"
    );
    assert.equal(
        v.canAutoPreview({ asset_sizes: {} }, "model_glb").reason,
        "unknown_size"
    );

    const { modify, blockedUrls } = v.createPackageUrlModifier("pkg-123", {
        model_fbx: "mesh.fbx",
        texture_diffuse: "textures\\diffuse.png",
    });

    assert.equal(modify("/blob/pkg-123/model_fbx"), "/blob/pkg-123/model_fbx");
    assert.equal(modify("https://app.rook.invalid/blob/pkg-123/texture_diffuse"), "/blob/pkg-123/texture_diffuse");
    assert.equal(modify("textures/diffuse.png"), "/blob/pkg-123/texture_diffuse");
    assert.equal(modify("./diffuse.png"), "/blob/pkg-123/texture_diffuse");
    assert.equal(modify("blob:https://app.rook.invalid/abc"), "blob:https://app.rook.invalid/abc");
    assert.equal(modify("data:image/png;base64,AA=="), "data:image/png;base64,AA==");

    const shouldBlock = [
        "https://evil.example/a.png",
        "//evil.example/a.png",
        "../secret.png",
        "/blob/other-pkg/model_glb",
        "file:///C:/secret.png",
        "data:text/html,<script>1</script>",
        "undeclared.png",
    ];
    for (const bad of shouldBlock) {
        assert.equal(modify(bad), "data:application/octet-stream,", `Expected block for ${bad}`);
    }
    assert.equal(blockedUrls.length, shouldBlock.length);
});

test("reconstructionBridgeCall preserves details and recovery banner survives tab reload", async () => {
    const h = createReconstructHarness({
        job_status: async (args) => ({
            success: true,
            data: { job_id: args.job_id, state: "running", stage: "retopology" },
        }),
    });

    await h.run(`(async () => {
        try {
            await reconstructionBridgeCall("remove_background", { artifact_id: "a1" });
        } catch (_) {}
    })()`);

    // Verify err.details is preserved from response.data
    const errWithDetails = await h.run(`(async () => {
        window.rookBridge.invoke = async () => ({
            success: false,
            data: { code: "unknown_disposition", message: "Timeout before handle recorded", details: { disposition: "unknown", job_id: "job-uncertain-1" } }
        });
        try {
            await reconstructionBridgeCall("submit_job", {});
        } catch (err) {
            return err;
        }
    })()`);
    assert.equal(errWithDetails.details.disposition, "unknown");
    assert.equal(errWithDetails.details.job_id, "job-uncertain-1");

    // Re-run with normal mock and test recovery banner persistence across onEnter()
    const h2 = createReconstructHarness({
        job_status: async (args) => ({
            success: true,
            data: { job_id: args.job_id, state: "complete", stage: "done" },
        }),
        job_result: async (args) => ({
            success: true,
            data: {
                job_id: args.job_id,
                package_id: "pkg-rec-1",
                asset_roles: ["model_stl"],
                asset_sizes: { model_stl: 1024 },
                resolved_import_role: null,
            },
        }),
    });

    h2.run(`Reconstruct.reportUncertainJob("job-uncertain-1", "Connection dropped after submit")`);
    assert.equal(h2.get("reconstruct-recovery-banner").classList.contains("hidden"), false);
    assert.equal(h2.get("studio-recovery-banner").classList.contains("hidden"), false);

    await h2.run("Reconstruct.onEnter()");
    await new Promise(r => setImmediate(r));
    assert.equal(h2.get("reconstruct-recovery-banner").classList.contains("hidden"), false);
    assert.match(h2.get("reconstruct-balance-pill").textContent, /Tripo 109\.8 credits/);

    await h2.get("reconstruct-recovery-inspect").fire("click");
    await new Promise(r => setImmediate(r));
    assert.ok(h2.calls.some(c => c.args.op === "job_status" && c.args.job_id === "job-uncertain-1"));

    await h2.get("reconstruct-recovery-dismiss").fire("click");
    assert.equal(h2.get("reconstruct-recovery-banner").classList.contains("hidden"), true);
    assert.equal(h2.get("studio-recovery-banner").classList.contains("hidden"), true);
});

test("unlocked T3D filters text_only models, gates dynamic options via ignored_when, and submits prompt", async () => {
    const h = createReconstructHarness({
        submit_job: async (args) => ({
            success: true,
            data: { job_id: "job-t3d-1", state: "queued" },
        }),
        job_status: async (args) => ({
            success: true,
            data: { job_id: args.job_id, state: "complete" },
        }),
        job_result: async () => ({
            success: true,
            data: {
                result_artifact_id: "pkg-t3d-1",
                result_available: true,
                package: {
                    asset_roles: ["model_glb"],
                    asset_sizes: { model_glb: 1024 },
                    resolved_import_role: "model_glb",
                },
            },
        }),
    });

    await h.run("Reconstruct.onEnter()");
    // Switch mode to t3d by clicking t3d segmented button
    const t3dBtn = h.get("reconstruct-mode-radios").children.find(b => b.dataset.mode === "t3d");
    await t3dBtn.fire("click");

    assert.equal(h.get("reconstruct-model-select").value, "tripo/v3.0-t3d");
    assert.equal(h.get("reconstruct-submit-btn").disabled, false);

    // Enable quad option -> ignored_when rule must disable & hide dynamic pbr control
    const dyn = h.get("reconstruct-dynamic-options");
    const inputs = [];
    const collectInputs = (node) => {
        if (node.id && String(node.id).startsWith("reconstruct-opt-")) inputs.push(node);
        node.children.forEach(collectInputs);
    };
    collectInputs(dyn);

    const quadInput = inputs.find(i => i.id === "reconstruct-opt-quad");
    const faceInput = inputs.find(i => i.id === "reconstruct-opt-face_limit");
    const pbrInput = inputs.find(i => i.id === "reconstruct-opt-pbr");
    assert.ok(quadInput && faceInput && pbrInput);

    quadInput.checked = true;
    await quadInput.fire("change");
    faceInput.value = "12000";
    await faceInput.fire("input");

    assert.equal(pbrInput.disabled, true);

    h.get("reconstruct-prompt").value = "sculpted brass stool";
    await h.get("reconstruct-submit-btn").fire("click");

    const submitCall = h.calls.find(c => c.args.op === "submit_job");
    assert.ok(submitCall, "Expected submit_job bridge call");
    assert.equal(submitCall.args.model_id, "tripo/v3.0-t3d");
    assert.equal(submitCall.args.prompt, "sculpted brass stool");
    assert.equal(submitCall.args.source_artifact_id, undefined);
    assert.equal(submitCall.args.views, undefined);
    assert.deepEqual(JSON.parse(JSON.stringify(submitCall.args.options)), {
        quad: true,
        face_limit: 12000,
    });
});

test("Smart Import disables STL-only packages, forwards quad SubD params, repairs provenance, and submits postprocess", async () => {
    let importShouldFailOnce = true;
    const h = createReconstructHarness({
        job_result: async (args) => {
            if (args.job_id === "job-stl") {
                return {
                    success: true,
                    data: {
                        job_id: "job-stl",
                        result_artifact_id: "pkg-stl",
                        result_available: true,
                        package: {
                            asset_roles: ["model_stl"],
                            asset_sizes: { model_stl: 2048 },
                            resolved_import_role: null,
                        },
                    },
                };
            }
            return {
                success: true,
                data: {
                    job_id: "job-quad",
                    result_artifact_id: "pkg-quad",
                    result_available: true,
                    package: {
                        topology: "quad",
                        asset_roles: ["model_fbx"],
                        asset_sizes: { model_fbx: 4096 },
                        resolved_import_role: "model_fbx",
                    },
                },
            };
        },
        import_package: async (args) => {
            if (importShouldFailOnce && !args.repair_imported_ids) {
                importShouldFailOnce = false;
                return {
                    success: false,
                    data: {
                        code: "association_failed",
                        message: "Object was baked but provenance association failed",
                        details: { import_id: "imp-77", imported_ids: ["rhino-obj-1"] },
                    },
                };
            }
            return {
                success: true,
                data: {
                    imported_ids: ["rhino-obj-1"],
                    asset_role: "model_fbx",
                    import_mode_applied: args.import_mode || "subd",
                },
            };
        },
        postprocess_job: async () => ({
            success: true,
            data: { job_id: "job-pp-1", state: "queued" },
        }),
        job_status: async (args) => ({
            success: true,
            data: { job_id: args.job_id, state: "complete" },
        }),
    });

    // Wire a queue row click for Open button + verify STL-only package disables import
    await h.run("Reconstruct.onEnter()");
    h.get("reconstruct-import-mode").children.push(
        Object.assign(new h.context.Element("option"), { value: "auto" }),
        Object.assign(new h.context.Element("option"), { value: "subd" }),
        Object.assign(new h.context.Element("option"), { value: "mesh" }),
    );

    const clickOpenFor = async (jobId) => {
        const fakeBtn = new h.context.Element("button");
        fakeBtn.classList.add("reconstruct-queue-open");
        fakeBtn.dataset.id = jobId;
        await h.get("reconstruct-jobs-list").fire("click", { target: fakeBtn });
        await new Promise(r => setImmediate(r));
    };

    await clickOpenFor("job-stl");
    assert.equal(h.get("reconstruct-import-btn").disabled, true);
    assert.match(h.get("reconstruct-viewer-status").textContent, /Preview skipped/);

    await clickOpenFor("job-quad");
    assert.equal(h.get("reconstruct-import-btn").disabled, false);
    assert.equal(h.get("reconstruct-import-mode").value, "subd");

    h.get("reconstruct-import-target-size").value = "1200";
    h.get("reconstruct-import-size-axis").value = "max_dimension";
    h.get("reconstruct-import-grounding").value = "world_z0";
    h.get("reconstruct-import-layer").value = "Props::Stool";

    await h.get("reconstruct-import-btn").fire("click");
    const firstImport = h.calls.find(c => c.args.op === "import_package");
    assert.equal(firstImport.args.package_id, "pkg-quad");
    assert.equal(firstImport.args.import_mode, "subd");
    assert.equal(firstImport.args.target_size, 1200);
    assert.equal(firstImport.args.size_axis, "max_dimension");
    assert.equal(firstImport.args.grounding, "world_z0");
    assert.equal(firstImport.args.targetLayer, "Props::Stool");
    assert.equal(h.get("reconstruct-repair-btn").classList.contains("hidden"), false);

    await h.get("reconstruct-repair-btn").fire("click");
    const repairCall = h.calls.filter(c => c.args.op === "import_package")[1];
    assert.equal(repairCall.args.import_id, "imp-77");
    assert.deepEqual(Array.from(repairCall.args.repair_imported_ids), ["rhino-obj-1"]);

    h.get("reconstruct-retopo-faces").value = "6500";
    await h.get("reconstruct-retopo-btn").fire("click");
    await new Promise(r => setImmediate(r));
    const retopoCall = h.calls.find(c => c.args.op === "postprocess_job" && c.args.operation === "retopology");
    assert.equal(retopoCall.args.source_package_id, "pkg-quad");
    assert.deepEqual(JSON.parse(JSON.stringify(retopoCall.args.options)), { quad: true, face_limit: 6500 });

    h.get("reconstruct-convert-format").value = "OBJ";
    await h.get("reconstruct-convert-btn").fire("click");
    await new Promise(r => setImmediate(r));
    const convertCall = h.calls.find(c => c.args.op === "postprocess_job" && c.args.operation === "convert");
    assert.equal(convertCall.args.source_package_id, "pkg-quad");
    assert.deepEqual(JSON.parse(JSON.stringify(convertCall.args.options)), { target_format: "OBJ" });
});

test("reconstruct-viewer resolves OBJ/MTL /blob/pkg/filename, converts inline GLB data URIs, pauses hidden loop, and rejects superseded loads", async () => {
    const created = [];
    const revoked = [];
    class FakeBlob {
        constructor(parts, opts) { this.parts = parts; this.type = opts && opts.type; }
    }
    const FakeURL = {
        createObjectURL(blob) { const u = `blob:https://app.rook.invalid/mock-${created.length + 1}`; created.push({ u, blob }); return u; },
        revokeObjectURL(u) { revoked.push(u); },
    };

    const objModContext = vm.createContext({ window: {}, URL: FakeURL, Blob: FakeBlob, atob, console });
    vm.runInContext(fs.readFileSync(path.join(resourcesDir, "reconstruct-viewer.js"), "utf8"), objModContext);
    const v = objModContext.window.RookReconstructViewer;

    const mod = v.createPackageUrlModifier("pkg-obj", {
        model_obj: "mesh.obj",
        material_mtl: "mesh.mtl",
        texture_diffuse: "albedo.png",
    });
    assert.equal(mod.modify("/blob/pkg-obj/albedo.png"), "/blob/pkg-obj/texture_diffuse");
    assert.equal(mod.modify("https://app.rook.invalid/blob/pkg-obj/albedo.png"), "/blob/pkg-obj/texture_diffuse");
    assert.equal(mod.modify("/blob/pkg-obj/undeclared.png"), "data:application/octet-stream,");

    const glbBinUrl = mod.modify("data:application/octet-stream;base64,AQID");
    assert.match(glbBinUrl, /^blob:https:\/\/app\.rook\.invalid\//);
    const glbImgUrl = mod.modify("data:image/png;base64,AA==");
    assert.match(glbImgUrl, /^blob:https:\/\/app\.rook\.invalid\//);
    mod.revokeBlobUrls();
    assert.equal(revoked.length, 2);

    // Test superseded load disposal & pause when hidden via mock Three.js runtime
    let disposedCount = 0;
    let rafCount = 0;
    const deferredLoads = [];
    const win = {
        devicePixelRatio: 1,
        requestAnimationFrame() { rafCount++; return rafCount; },
        cancelAnimationFrame() {},
    };
    const fakeThree = {
        WebGLRenderer: class { constructor() { this.domElement = { style: {} }; } setPixelRatio() {} setSize() {} render() {} dispose() {} },
        Scene: class { constructor() { this.children = []; } add(x) { this.children.push(x); } remove(x) { this.children = this.children.filter(c => c !== x); } },
        PerspectiveCamera: class { constructor() { this.position = { set() {} }; } updateProjectionMatrix() {} },
        HemisphereLight: class {},
        AmbientLight: class {},
        DirectionalLight: class { constructor() { this.position = { set() {} }; } },
        GridHelper: class { constructor() { this.position = {}; } },
        MeshStandardMaterial: class { dispose() {} },
        Box3: class { setFromObject() { return this; } getSize(v) { v.x = 1; v.y = 1; v.z = 1; } getCenter(v) { v.x = 0; v.y = 0; v.z = 0; } getBoundingSphere(s) { s.radius = 1; } },
        Vector3: class {},
        Sphere: class {},
        LoadingManager: class { setURLModifier() {} },
    };
    const mkRoot = (name) => ({
        name,
        scale: { multiplyScalar() {} },
        position: { set() {} },
        userData: {},
        traverse(fn) {
            fn({
                isMesh: true,
                userData: {},
                geometry: { attributes: { position: { count: 3 } }, index: null, dispose() { disposedCount++; } },
                material: { wireframe: false, map: { isTexture: true, image: { src: "blob:https://app.rook.invalid/fbx-tex" }, dispose() {} }, dispose() {} },
            });
        },
    });
    win.RookThree = {
        THREE: fakeThree,
        OrbitControls: class { target = { set() {} }; update() {} dispose() {} },
        GLTFLoader: class {
            loadAsync(url) {
                return new Promise((resolve) => deferredLoads.push({ url, resolve }));
            }
        },
        FBXLoader: class {},
        OBJLoader: class {},
        MTLLoader: class {},
    };

    const inspCtx = vm.createContext({ window: win, URL: FakeURL, Blob: FakeBlob, atob, console });
    vm.runInContext(fs.readFileSync(path.join(resourcesDir, "reconstruct-viewer.js"), "utf8"), inspCtx);
    const hostEl = { clientWidth: 300, clientHeight: 200, appendChild() {} };
    const inspector = inspCtx.window.RookReconstructViewer.createInspector(hostEl);

    const pA = inspector.loadPackage({ artifact_id: "pkg-A", asset_roles: ["model_glb"], asset_sizes: { model_glb: 100 } });
    const pB = inspector.loadPackage({ artifact_id: "pkg-B", asset_roles: ["model_glb"], asset_sizes: { model_glb: 100 } });
    assert.equal(deferredLoads.length, 2);

    // Resolve B first, then stale A -> A must return superseded and dispose its geometry + FBX texture blob URL!
    deferredLoads[1].resolve({ scene: mkRoot("B") });
    const resB = await pB;
    assert.equal(resB.loaded, true);

    deferredLoads[0].resolve({ scene: mkRoot("A") });
    const resA = await pA;
    assert.equal(resA.loaded, false);
    assert.equal(resA.reason, "superseded");
    assert.ok(disposedCount >= 1);
    assert.ok(revoked.includes("blob:https://app.rook.invalid/fbx-tex"));

    const rafBeforePause = rafCount;
    inspector.setActive(false);
    assert.equal(rafCount, rafBeforePause);
});

test("Round 1 UI guards: isolated provenance repair + metadata, no double submit on mode click, variant strip from list_jobs, accepted/no-id recovery, Studio image route, image mode gating, retopo bounds, local_stop_only", async () => {
    let releaseSubmit;
    let releaseImportA;
    let releaseBal1;
    let balCall = 0;

    const h = createReconstructHarness({
        provider_balance: async () => {
            balCall++;
            if (balCall === 1) {
                return new Promise((resolve) => {
                    releaseBal1 = () => resolve({ success: true, data: { available: true, balance: 50.0, unit: "credits" } });
                });
            }
            return { success: true, data: { available: true, balance: 99.0, unit: "credits" } };
        },
        models: async () => ({
            success: true,
            data: {
                models: [
                    {
                        model_id: "tripo/v3.1/image-to-model",
                        provider: "tripo",
                        display_name: "Tripo I3D",
                        supports_single_image: true,
                        supports_multi_view: false,
                        input: { mode: "single_image", min_views: 1 },
                        prompt: { supported: false, required: false },
                    },
                    {
                        model_id: "tripo/v3.1/multiview-to-model",
                        provider: "tripo",
                        display_name: "Tripo MV3D",
                        supports_single_image: true,
                        supports_multi_view: true,
                        input: {
                            mode: "multi_view_labeled",
                            min_views: 2,
                            view_slots: [{ role: "front" }, { role: "back" }, { role: "left" }, { role: "right" }],
                        },
                        prompt: { supported: false, required: false },
                    },
                    {
                        model_id: "tripo/v3.1/text-to-model",
                        provider: "tripo",
                        display_name: "Tripo T3D",
                        supports_multi_view: false,
                        input: { mode: "text_only" },
                        prompt: { supported: true, required: true },
                    },
                ],
                postprocess_models: [
                    {
                        model_id: "tripo/v3.0/retopology",
                        operation_kind: "retopology",
                        options: [{ key: "face_limit", kind: "integer", min: 500, max: 10000, step: 500, default: 8000 }],
                    },
                ],
            },
        }),
        list_jobs: async () => ({
            success: true,
            data: {
                jobs: [
                    {
                        job_id: "job-root",
                        state: "complete",
                        provider: "tripo",
                        model_id: "tripo/v3.1/image-to-model",
                        result_artifact_id: "pkg-A",
                        root_package_id: "pkg-A",
                        operation: "image_to_model",
                        result_available: true,
                    },
                    {
                        job_id: "job-child",
                        state: "complete",
                        provider: "tripo",
                        model_id: "tripo/v3.0/retopology",
                        result_artifact_id: "pkg-B",
                        root_package_id: "pkg-A",
                        parent_package_id: "pkg-A",
                        operation: "retopology",
                        result_available: true,
                    },
                    {
                        job_id: "job-running",
                        state: "running",
                        provider: "tripo",
                        model_id: "tripo/v3.1/image-to-model",
                    },
                ],
            },
        }),
        job_result: async (args) => {
            if (args.job_id === "job-studio-bg") {
                return {
                    success: true,
                    data: {
                        job_id: "job-studio-bg",
                        result_artifact_id: "img-bg-1",
                        result_available: true,
                        result_kind: "preprocessed_image",
                        package: null,
                    },
                };
            }
            const pkgId = args.job_id === "job-child" ? "pkg-B" : "pkg-A";
            return {
                success: true,
                data: {
                    job_id: args.job_id,
                    result_artifact_id: pkgId,
                    result_available: true,
                    result_kind: "reconstruction_package",
                    package: {
                        root_package_id: "pkg-A",
                        operation: pkgId === "pkg-B" ? "retopology" : "image_to_model",
                        topology: "dynamic",
                        mesh_stats: { vertices: 100, faces: 50, quads: 48, triangles: 2 },
                        asset_roles: ["model_fbx"],
                        asset_sizes: { model_fbx: 2048 },
                        resolved_import_role: "model_fbx",
                    },
                },
            };
        },
        import_package: async (args) => {
            if (args.package_id === "pkg-A" && !args.repair_imported_ids) {
                return new Promise((resolve) => {
                    releaseImportA = () => resolve({
                        success: false,
                        data: {
                            code: "import_history_failed",
                            message: "history failed",
                            details: {
                                import_id: "imp-A",
                                imported_ids: ["obj-A1"],
                                asset_role: "model_fbx",
                                import_mode_applied: "subd",
                                job_id: "job-root",
                                path: "C:\\staged\\a.fbx",
                                source_path: "C:\\pkg\\a.fbx",
                                applied_transform: { scale_factor: 2.0 },
                                warnings: ["warn_a"],
                            },
                        },
                    });
                });
            }
            return { success: true, data: { imported_ids: args.repair_imported_ids || ["obj-B1"], asset_role: "model_fbx", import_mode_applied: "subd" } };
        },
        submit_job: async () => new Promise((resolve) => {
            releaseSubmit = () => resolve({
                success: false,
                data: { code: "unknown_disposition", message: "Timeout before handle", details: { disposition: "unknown" } },
            });
        }),
        cancel_job: async () => ({ success: true, data: { state: "cancelled", local_stop_only: true } }),
        job_status: async (args) => ({ success: true, data: { job_id: args.job_id, state: "complete" } }),
    });

    // Populate undeclared MV3D slot ("top") to test P2-6 slot filtering/hiding
    const topSlotEl = new h.context.Element("div");
    topSlotEl.dataset.slot = "top";
    const backSlotEl = new h.context.Element("div");
    backSlotEl.dataset.slot = "back";
    h.get("reconstruct-mv-slots").appendChild(topSlotEl);
    h.get("reconstruct-mv-slots").appendChild(backSlotEl);
    h.get("reconstruct-import-mode").children.push(
        Object.assign(new h.context.Element("option"), { value: "mesh" }),
        Object.assign(new h.context.Element("option"), { value: "subd" }),
    );

    await h.run("Reconstruct.onEnter()");
    // Stale balance sequence test: fire a second balance refresh, resolve newer (99) first, then delayed first (50) -> must stay 99!
    await h.run("Reconstruct.onEnter()");
    await new Promise(r => setImmediate(r));
    releaseBal1();
    await new Promise(r => setImmediate(r));
    assert.match(h.get("reconstruct-balance-pill").textContent, /Tripo 99 credits/);

    // I3D must exclude MV3D model (min_views > 1), disable prompt (supported === false)
    const i3dOptionIds = h.get("reconstruct-model-select").options.map(o => o.value);
    assert.deepEqual(i3dOptionIds, ["tripo/v3.1/image-to-model"]);
    assert.equal(h.get("reconstruct-prompt").disabled, true);

    // MV3D hides unsupported "top" slot & requires valid min_views from declared slots only
    const mv3dBtn = h.get("reconstruct-mode-radios").children.find(b => b.dataset.mode === "mv3d");
    await mv3dBtn.fire("click");
    assert.equal(topSlotEl.classList.contains("hidden"), true);
    assert.equal(backSlotEl.classList.contains("hidden"), false);

    // Mode re-click during pending T3D submit must NOT allow double submit (P1-2)
    const t3dBtn = h.get("reconstruct-mode-radios").children.find(b => b.dataset.mode === "t3d");
    await t3dBtn.fire("click");
    h.get("reconstruct-prompt").value = "brass lamp";
    const pendingSubmit = h.get("reconstruct-submit-btn").fire("click");
    await t3dBtn.fire("click");
    assert.equal(h.get("reconstruct-submit-btn").disabled, true);
    await h.get("reconstruct-submit-btn").fire("click");
    assert.equal(h.calls.filter(c => c.args.op === "submit_job").length, 1);

    // Unknown disposition with NO job_id -> banner shows "View Job History" (P2-5)
    releaseSubmit();
    await pendingSubmit;
    assert.equal(h.get("reconstruct-recovery-banner").classList.contains("hidden"), false);
    assert.equal(h.get("reconstruct-recovery-inspect").textContent, "View Job History");

    // Variant strip from list_jobs + quad mesh_stats SubD default (P2-1 + P2-9)
    const openBtnA = new h.context.Element("button");
    openBtnA.classList.add("reconstruct-queue-open");
    openBtnA.dataset.id = "job-root";
    await h.get("reconstruct-jobs-list").fire("click", { target: openBtnA });
    await new Promise(r => setImmediate(r));
    assert.equal(h.get("reconstruct-variant-strip").classList.contains("hidden"), false);
    assert.equal(h.get("reconstruct-import-mode").value, "subd");

    // P1-1 + P2-3: Start import on pkg-A, switch to pkg-B before A rejects -> B has no repair btn, returning to A keeps full A receipt
    const pendingImpA = h.get("reconstruct-import-btn").fire("click");
    const openBtnB = new h.context.Element("button");
    openBtnB.classList.add("reconstruct-queue-open");
    openBtnB.dataset.id = "job-child";
    await h.get("reconstruct-jobs-list").fire("click", { target: openBtnB });
    await new Promise(r => setImmediate(r));
    releaseImportA();
    await pendingImpA;
    assert.equal(h.get("reconstruct-repair-btn").classList.contains("hidden"), true);

    await h.get("reconstruct-jobs-list").fire("click", { target: openBtnA });
    await new Promise(r => setImmediate(r));
    assert.equal(h.get("reconstruct-repair-btn").classList.contains("hidden"), false);
    await h.get("reconstruct-repair-btn").fire("click");
    const repairReq = h.calls.filter(c => c.args.op === "import_package").pop().args;
    assert.equal(repairReq.package_id, "pkg-A");
    assert.equal(repairReq.import_id, "imp-A");
    assert.equal(repairReq.assetRole, "model_fbx");
    assert.equal(repairReq.import_mode_applied, "subd");
    assert.equal(repairReq.job_id, "job-root");
    assert.equal(repairReq.applied_transform.scale_factor, 2.0);

    // P2-8: Out-of-range retopo faces rejected client-side
    h.get("reconstruct-retopo-faces").value = "20000";
    await h.get("reconstruct-retopo-btn").fire("click");
    assert.equal(h.calls.some(c => c.args.op === "postprocess_job"), false);
    assert.match(h.get("reconstruct-postprocess-status").textContent, /500 and 10000/);

    // P2-10: Tripo local_stop_only cancel shows honest local tracking message
    const cancelBtn = new h.context.Element("button");
    cancelBtn.classList.add("reconstruct-queue-cancel");
    cancelBtn.dataset.id = "job-running";
    await h.get("reconstruct-jobs-list").fire("click", { target: cancelBtn });
    await new Promise(r => setImmediate(r));
    assert.match(h.get("reconstruct-status-message").textContent, /Local tracking stopped/);

    // P2-4: Inspecting a recovered preprocessed_image routes out of Reconstruct instead of rendering empty 3D viewer
    let studioArtifactRendered = null;
    h.context.renderStudioGeneratedArtifact = (id) => { studioArtifactRendered = id; };
    h.run('Reconstruct.reportUncertainJob("job-studio-bg", "timeout", "accepted")');
    assert.equal(h.get("reconstruct-recovery-inspect").textContent, "Inspect Job");
    await h.run('Reconstruct.inspectRecoveredJob("job-studio-bg")');
    assert.equal(studioArtifactRendered, "img-bg-1");
});

test("Round 2 guards: renderer.clear & FBX blob tracking, concurrent imports & multi-receipt repair, Resume/Inspect gen guard, View Job History -> all filter, poll timeout & local_stop_only", async () => {
    const revoked = [];
    const FakeURL = { createObjectURL: () => "blob:https://app.rook.invalid/x", revokeObjectURL: (u) => revoked.push(u) };
    const ctx = vm.createContext({ window: {}, URL: FakeURL, Blob: class {}, atob, console });
    vm.runInContext(fs.readFileSync(path.join(resourcesDir, "reconstruct-viewer.js"), "utf8"), ctx);
    const mod = ctx.window.RookReconstructViewer.createPackageUrlModifier("pkg-1", {});
    assert.equal(mod.modify("blob:https://app.rook.invalid/fbx-early"), "blob:https://app.rook.invalid/fbx-early");
    mod.revokeBlobUrls();
    assert.ok(revoked.includes("blob:https://app.rook.invalid/fbx-early"));

    let clearCalls = 0;
    const inspCtx = vm.createContext({
        window: {
            devicePixelRatio: 1,
            requestAnimationFrame: () => 1,
            cancelAnimationFrame() {},
            RookThree: {
                THREE: {
                    WebGLRenderer: class { constructor() { this.domElement = { style: {} }; } setPixelRatio() {} setSize() {} render() {} clear() { clearCalls++; } dispose() {} },
                    Scene: class { constructor() { this.children = []; } add(x) { this.children.push(x); } remove(x) { this.children = this.children.filter(c => c !== x); } },
                    PerspectiveCamera: class { constructor() { this.position = { set() {} }; } updateProjectionMatrix() {} },
                    HemisphereLight: class {},
                    DirectionalLight: class { constructor() { this.position = { set() {} }; } },
                    GridHelper: class { constructor() { this.position = {}; } },
                    MeshStandardMaterial: class { dispose() {} },
                    Box3: class { setFromObject() { return this; } getSize(v) { v.x = 1; v.y = 1; v.z = 1; } getCenter(v) { v.x = 0; v.y = 0; v.z = 0; } getBoundingSphere(s) { s.radius = 1; } },
                    Vector3: class {},
                    Sphere: class {},
                    LoadingManager: class { setURLModifier() {} },
                },
                OrbitControls: class { target = { set() {} }; update() {} dispose() {} },
                GLTFLoader: class { async loadAsync() { return { scene: { scale: { multiplyScalar() {} }, position: { set() {} }, userData: {}, traverse() {} } }; } },
                FBXLoader: class {},
                OBJLoader: class {},
                MTLLoader: class {},
            },
        },
        URL: FakeURL, Blob: class {}, atob, console,
    });
    vm.runInContext(fs.readFileSync(path.join(resourcesDir, "reconstruct-viewer.js"), "utf8"), inspCtx);
    const insp = inspCtx.window.RookReconstructViewer.createInspector({ clientWidth: 300, clientHeight: 200, appendChild() {} });
    await insp.loadPackage({ artifact_id: "pkg-clr", asset_roles: ["model_glb"], asset_sizes: { model_glb: 100 } });
    const clearsBefore = clearCalls;
    insp.clearModel();
    assert.ok(clearCalls > clearsBefore);

    // Concurrent import & multi-receipt repair + Resume/poll race + poll timeout + local_stop_only + View Job History filter
    let releaseImportA, releaseImportB;
    let releaseResumeA;
    let failCount = 0;
    const h = createReconstructHarness({
        job_result: async (args) => ({
            success: true,
            data: {
                job_id: args.job_id,
                result_artifact_id: args.job_id === "job-B" ? "pkg-B" : "pkg-A",
                result_available: true,
                result_kind: "reconstruction_package",
                package: { asset_roles: ["model_glb"], asset_sizes: { model_glb: 100 }, resolved_import_role: "model_glb" },
            },
        }),
        import_package: async (args) => {
            if (args.repair_imported_ids) return { success: true, data: { imported_ids: args.repair_imported_ids } };
            if (args.package_id === "pkg-B") {
                return new Promise((r) => { releaseImportB = r; });
            }
            failCount++;
            if (failCount === 1) {
                return new Promise((r) => { releaseImportA = r; });
            }
            return {
                success: false,
                data: { code: "import_history_failed", message: "hist2", details: { import_id: "imp-A2", imported_ids: ["o2"] } },
            };
        },
        job_status: async (args) => {
            if (args.job_id === "job-resume-A") {
                return new Promise((r) => { releaseResumeA = r; });
            }
            if (args.job_id === "job-cancelled-local") {
                return { success: true, data: { job_id: args.job_id, state: "cancelled", error: { details: { local_stop_only: true } } } };
            }
            if (args.job_id === "job-timeout-acc") {
                return { success: false, data: { code: "network_timeout", message: "lost connection" } };
            }
            return { success: true, data: { job_id: args.job_id, state: "complete" } };
        },
    });

    // Queue filter DOM buttons so setQueueFilter toggles .active
    for (const f of ["active", "complete", "failed", "all"]) {
        const b = new h.context.Element("button");
        b.classList.add("reconstruct-queue-filter");
        b.dataset.queueFilter = f;
        h.get("reconstruct-queue-filters").appendChild(b);
    }

    await h.run("Reconstruct.onEnter()");
    const open = async (jobId) => {
        const btn = new h.context.Element("button");
        btn.classList.add("reconstruct-queue-open");
        btn.dataset.id = jobId;
        await h.get("reconstruct-jobs-list").fire("click", { target: btn });
        await new Promise(r => setImmediate(r));
    };

    // Start import A, switch to B, start import B, finish A -> button must stay disabled ("Importing...") for B!
    await open("job-A");
    const pImpA = h.get("reconstruct-import-btn").fire("click");
    await open("job-B");
    const pImpB = h.get("reconstruct-import-btn").fire("click");
    releaseImportA({ success: false, data: { code: "import_history_failed", message: "hist1", details: { import_id: "imp-A1", imported_ids: ["o1"] } } });
    await pImpA;
    assert.equal(h.get("reconstruct-import-btn").disabled, true);
    assert.equal(h.get("reconstruct-import-btn").textContent, "Importing…");
    releaseImportB({ success: true, data: { imported_ids: ["b1"] } });
    await pImpB;
    assert.equal(h.get("reconstruct-import-btn").disabled, false);

    // Second failed import on pkg-A keeps both receipts (imp-A2 repaired first, imp-A1 still available after)
    await open("job-A");
    await h.get("reconstruct-import-btn").fire("click");
    assert.equal(h.get("reconstruct-repair-btn").classList.contains("hidden"), false);
    await h.get("reconstruct-repair-btn").fire("click");
    assert.equal(h.calls.filter(c => c.args.op === "import_package" && c.args.repair_imported_ids).pop().args.import_id, "imp-A2");
    assert.equal(h.get("reconstruct-repair-btn").classList.contains("hidden"), false);
    await h.get("reconstruct-repair-btn").fire("click");
    assert.equal(h.calls.filter(c => c.args.op === "import_package" && c.args.repair_imported_ids).pop().args.import_id, "imp-A1");
    assert.equal(h.get("reconstruct-repair-btn").classList.contains("hidden"), true);

    // Stale Resume A superseded by Open B -> resolving A must NOT replace pkg-B!
    const resBtn = new h.context.Element("button");
    resBtn.classList.add("reconstruct-queue-resume");
    resBtn.dataset.id = "job-resume-A";
    await h.get("reconstruct-jobs-list").fire("click", { target: resBtn });
    await open("job-B");
    releaseResumeA({ success: true, data: { job_id: "job-resume-A", state: "complete" } });
    await new Promise(r => setImmediate(r));
    assert.match(h.get("reconstruct-result-meta").innerHTML, /pkg-B/);

    // Cancelled poll with local_stop_only keeps honest remote-task copy
    await h.run('Reconstruct.inspectRecoveredJob("job-cancelled-local")');
    assert.match(h.get("reconstruct-status-message").textContent, /Local tracking stopped/);

    // Accepted job poll transport failure preserves recovery banner with job_id
    await h.run('Reconstruct.inspectRecoveredJob("job-timeout-acc").catch(() => {})');
    assert.equal(h.get("reconstruct-recovery-banner").classList.contains("hidden"), false);
    assert.equal(h.get("reconstruct-recovery-inspect").textContent, "Inspect Job");

    // Studio "View Job History" click (no job_id) sets filter to "all" even through onEnter()
    h.context.currentView = "studio";
    h.context.switchView = (v) => { h.context.currentView = v; if (v === "reconstruct") h.run("Reconstruct.onEnter()"); };
    h.run('Reconstruct.reportUncertainJob(null, "lost", "unknown")');
    await h.get("studio-recovery-inspect").fire("click");
    await new Promise(r => setImmediate(r));
    const allFilterBtn = h.get("reconstruct-queue-filters").children.find(b => b.dataset.queueFilter === "all");
    assert.equal(allFilterBtn.classList.contains("active"), true);
});

test("Round 3 guards: Studio poll_recoverable stays recoverable, unknown disposition preserved until confirmed, job_result failure keeps banner, onLeave blocks Studio redirect, repair receipt rotates on failure, delayed onEnter cannot reset all filter", async () => {
    let releaseModelsFirst;
    let modelCalls = 0;
    let studioCalls = 0;
    let failRepairOnce = true;

    const h = createReconstructHarness({
        models: async () => {
            modelCalls++;
            if (modelCalls === 1) {
                return new Promise((r) => {
                    releaseModelsFirst = () => r({ success: true, data: { models: [] } });
                });
            }
            return { success: true, data: { models: [] } };
        },
        remove_background: async () => ({ success: true, data: { job_id: "bg-rec-1" } }),
        job_status: async (args) => {
            if (args.job_id === "bg-rec-1") {
                return { success: true, data: { job: { job_id: "bg-rec-1", state: "error", error: { details: { poll_recoverable: true } } } } };
            }
            if (args.job_id === "job-unknown-1") {
                return { success: false, data: { code: "network_timeout", message: "still unreachable" } };
            }
            return { success: true, data: { job_id: args.job_id, state: "complete" } };
        },
        job_result: async (args) => {
            if (args.job_id === "job-res-fail") {
                return { success: false, data: { code: "result_timeout", message: "fetch failed" } };
            }
            if (args.job_id === "job-bg-late") {
                return { success: true, data: { job_id: "job-bg-late", result_artifact_id: "img-late", result_available: true, result_kind: "preprocessed_image", package: null } };
            }
            return {
                success: true,
                data: {
                    job_id: args.job_id,
                    result_artifact_id: "pkg-R",
                    result_available: true,
                    result_kind: "reconstruction_package",
                    package: { asset_roles: ["model_glb"], asset_sizes: { model_glb: 100 }, resolved_import_role: "model_glb" },
                },
            };
        },
        import_package: async (args) => {
            if (args.repair_imported_ids) {
                if (failRepairOnce && args.import_id === "imp-new") {
                    failRepairOnce = false;
                    return { success: false, data: { code: "objects_missing", message: "undone objects" } };
                }
                return { success: true, data: { imported_ids: args.repair_imported_ids } };
            }
            return {
                success: false,
                data: {
                    code: "import_history_failed",
                    message: "hist",
                    details: { import_id: args.targetLayer === "L1" ? "imp-old" : "imp-new", imported_ids: ["id1"] },
                },
            };
        },
    });

    for (const f of ["active", "complete", "failed", "all"]) {
        const b = new h.context.Element("button");
        b.classList.add("reconstruct-queue-filter");
        b.dataset.queueFilter = f;
        h.get("reconstruct-queue-filters").appendChild(b);
    }

    // #8: Delayed onEnter #1 must not clobber #2's "all" filter
    const pEnter1 = h.run("Reconstruct.onEnter()");
    h.context.currentView = "studio";
    h.context.switchView = (v) => { h.context.currentView = v; if (v === "reconstruct") h.run("Reconstruct.onEnter()"); };
    h.run('Reconstruct.reportUncertainJob(null, "lost", "unknown")');
    await h.get("studio-recovery-inspect").fire("click");
    releaseModelsFirst();
    await pEnter1;
    await new Promise(r => setImmediate(r));
    assert.equal(h.get("reconstruct-queue-filters").children.find(b => b.dataset.queueFilter === "all").classList.contains("active"), true);

    // #2: Studio poll_recoverable error retains "accepted" recovery banner
    h.run(`Object.assign(el, {
        studioRemoveBgBtn: document.getElementById("studio-remove-bg-btn"),
        studioGenerateBtn: document.getElementById("studio-generate-btn"),
        studioPrompt: document.getElementById("studio-prompt"),
        studioModelSelect: document.getElementById("studio-model-select"),
        studioStatusMessage: document.getElementById("studio-status-message"),
        studioOperationStatus: document.getElementById("studio-operation-status"),
    });
    studioSource = { artifact_id: "src-1", role: "image" };`);
    await h.run("studioRemoveBackground()");
    assert.equal(h.get("studio-recovery-banner").classList.contains("hidden"), false);
    assert.match(h.get("studio-recovery-text").textContent, /accepted/);

    // #3: Unknown disposition stays "Submission outcome indeterminate" when inspect job_status fails
    h.run('Reconstruct.reportUncertainJob("job-unknown-1", "submit timeout", "unknown")');
    await h.run('Reconstruct.inspectRecoveredJob("job-unknown-1")');
    assert.match(h.get("reconstruct-recovery-text").textContent, /indeterminate/i);

    // #4: job_result failure keeps recovery banner visible
    h.run('Reconstruct.reportUncertainJob("job-res-fail", "timeout", "accepted")');
    await h.run('Reconstruct.inspectRecoveredJob("job-res-fail")');
    assert.equal(h.get("reconstruct-recovery-banner").classList.contains("hidden"), false);

    // #5: Leaving Reconstruct suppresses late preprocessed_image redirect to Studio
    h.context.renderStudioGeneratedArtifact = () => { studioCalls++; };
    h.context.currentView = "reconstruct";
    const lateOpen = h.run('(async () => { const p = Reconstruct.inspectRecoveredJob("job-bg-late"); Reconstruct.onLeave(); await p; })()');
    await lateOpen;
    assert.equal(studioCalls, 0);

    // #7: Failed newest receipt rotates so next Repair click repairs older valid receipt
    const openBtn = new h.context.Element("button");
    openBtn.classList.add("reconstruct-queue-open");
    openBtn.dataset.id = "job-pkg";
    await h.get("reconstruct-jobs-list").fire("click", { target: openBtn });
    await new Promise(r => setImmediate(r));
    h.get("reconstruct-import-layer").value = "L1";
    await h.get("reconstruct-import-btn").fire("click");
    h.get("reconstruct-import-layer").value = "L2";
    await h.get("reconstruct-import-btn").fire("click");
    await h.get("reconstruct-repair-btn").fire("click"); // fails imp-new -> rotates imp-old to top
    await h.get("reconstruct-repair-btn").fire("click"); // repairs imp-old
    const repairedIds = h.calls.filter(c => c.args.op === "import_package" && c.args.repair_imported_ids).map(c => c.args.import_id);
    assert.deepEqual(repairedIds, ["imp-new", "imp-old"]);
});

test("viewer rests model base on Y=0 grid and Reconstruct auto-surfaces complete jobs with format/size variant labels", async () => {
    // 1. Verify reconstruct-viewer places model minY at Y=0 rather than slicing through the grid.
    const posValues = [];
    const createdRoot = {
        scale: { multiplyScalar() {} },
        position: { set(x, y, z) { posValues.push([x, y, z]); } },
        traverse() {},
    };
    const boxWin = {
        devicePixelRatio: 1,
        requestAnimationFrame() { return 1; },
        cancelAnimationFrame() {},
    };
    const boxCtx = vm.createContext({
        window: boxWin,
        URL: { createObjectURL: () => "blob:test", revokeObjectURL() {} },
        atob,
        console,
    });
    boxWin.RookThree = {
        THREE: {
            WebGLRenderer: class { constructor() { this.domElement = {}; } setPixelRatio() {} setSize() {} render() {} clear() {} },
            Scene: class { add() {} remove() {} },
            PerspectiveCamera: class { constructor() { this.position = { set() {} }; } updateProjectionMatrix() {} },
            HemisphereLight: class {},
            DirectionalLight: class { constructor() { this.position = { set() {} }; } },
            GridHelper: class { constructor() { this.position = {}; } },
            MeshStandardMaterial: class { dispose() {} },
            Box3: class {
                constructor() { this.min = { x: -0.5, y: -0.4, z: -0.5 }; }
                setFromObject() { return this; }
                getSize(v) { v.x = 1; v.y = 0.8; v.z = 1; }
                getCenter(v) { v.x = 0.1; v.y = 0.0; v.z = -0.2; }
                getBoundingSphere(s) { s.radius = 0.9; }
            },
            Vector3: class {},
            Sphere: class {},
            LoadingManager: class { setURLModifier() {} },
        },
        OrbitControls: class { constructor() { this.target = { set() {} }; } update() {} },
        GLTFLoader: class { loadAsync() { return Promise.resolve({ scene: createdRoot }); } },
    };
    vm.runInContext(fs.readFileSync(path.join(resourcesDir, "reconstruct-viewer.js"), "utf8"), boxCtx);
    const insp = boxWin.RookReconstructViewer.createInspector({ clientWidth: 320, clientHeight: 240, appendChild() {} });
    const loadRes = await insp.loadPackage({ artifact_id: "pkg-y0", asset_roles: ["model_glb"], asset_sizes: { model_glb: 1000 } });
    assert.equal(loadRes.loaded, true);
    assert.equal(posValues.length, 1);
    assert.ok(posValues[0][1] > 0.6, `Expected positive Y shift so box.min.y rests on Y=0, got ${posValues[0][1]}`);

    // 2. Verify Reconstruct onEnter switches empty active filter to complete, auto-opens previewable job, and renders format+size pills
    const h = createReconstructHarness({
        models: async () => ({
            success: true,
            data: {
                models: [
                    { model_id: "tripo/v3.1/text-to-model", display_name: "Tripo T3D", provider: "tripo", input: { mode: "text_only" }, supports_single_image: false },
                ],
            },
        }),
        list_jobs: async () => ({
            success: true,
            data: {
                jobs: [
                    {
                        job_id: "j-t3d", state: "complete", stage: "complete", provider: "tripo",
                        model_id: "tripo/v3.1/text-to-model", operation: "text_to_model",
                        root_package_id: "pkg-t3d", result_artifact_id: "pkg-t3d", result_available: true,
                        primary_format: "GLB", primary_asset_bytes: 43600000, thumbnail_artifact_id: "pkg-t3d",
                    },
                    {
                        job_id: "j-obj-big", state: "complete", stage: "complete", provider: "tripo",
                        model_id: "tripo/convert", operation: "convert",
                        parent_package_id: "pkg-t3d", root_package_id: "pkg-t3d", result_artifact_id: "pkg-obj-big", result_available: true,
                        primary_format: "OBJ", primary_asset_bytes: 150700000, thumbnail_artifact_id: "pkg-t3d",
                    },
                    {
                        job_id: "j-obj-small", state: "complete", stage: "complete", provider: "tripo",
                        model_id: "tripo/convert", operation: "convert",
                        parent_package_id: "pkg-quad", root_package_id: "pkg-t3d", result_artifact_id: "pkg-obj-small", result_available: true,
                        primary_format: "OBJ", topology: "quad", primary_asset_bytes: 1010000, thumbnail_artifact_id: "pkg-t3d",
                    },
                ],
            },
        }),
        job_result: async (args) => ({
            success: true,
            data: {
                job_id: args.job_id,
                result_artifact_id: args.job_id === "j-obj-small" ? "pkg-obj-small" : "pkg-t3d",
                result_available: true,
                result_kind: "reconstruction_package",
                package: {
                    artifact_id: args.job_id === "j-obj-small" ? "pkg-obj-small" : "pkg-t3d",
                    root_package_id: "pkg-t3d",
                    thumbnail_artifact_id: "pkg-t3d",
                    asset_roles: args.job_id === "j-obj-small" ? ["model_obj"] : ["model_glb"],
                    asset_sizes: args.job_id === "j-obj-small" ? { model_obj: 1010000 } : { model_glb: 43600000 },
                    resolved_import_role: args.job_id === "j-obj-small" ? "model_obj" : "model_glb",
                },
            },
        }),
    });
    const filterBtns = [];
    for (const f of ["active", "complete", "failed", "all"]) {
        const b = new h.context.Element("button");
        b.classList.add("reconstruct-queue-filter");
        b.dataset.queueFilter = f;
        h.get("reconstruct-queue-filters").appendChild(b);
        filterBtns.push(b);
    }
    h.get("reconstruct-queue-filters").querySelectorAll = (sel) => (sel === ".reconstruct-queue-filter" ? filterBtns : []);

    await h.run("Reconstruct.onEnter()");
    await new Promise(r => setImmediate(r));
    assert.equal(filterBtns.find(b => b.dataset.queueFilter === "complete").classList.contains("active"), true);
    assert.match(h.get("reconstruct-variant-strip").innerHTML, /T3D · GLB · 43\.6 MB/);
    assert.match(h.get("reconstruct-variant-strip").innerHTML, /OBJ · 150\.7 MB/);
    assert.match(h.get("reconstruct-variant-strip").innerHTML, /Quad OBJ · 1\.0 MB/);
});

test("loadGallery collapses derived convert and retopology packages under one root 3D card with thumbnail", async () => {
    const pkgArtifacts = [
        {
            artifact_id: "pkg-root",
            kind: "reconstruction_package",
            created_at: "2026-12-14T21:38:32Z",
            root_package_id: "pkg-root",
            operation: "text_to_model",
            job_id: "job-root",
            files: [{ role: "model_glb" }, { role: "thumbnail" }],
        },
        {
            artifact_id: "pkg-retopo",
            kind: "reconstruction_package",
            created_at: "2026-12-14T21:38:41Z",
            parent_package_id: "pkg-root",
            root_package_id: "pkg-root",
            operation: "retopology",
            topology: "quad",
            job_id: "job-retopo",
            files: [{ role: "model_fbx" }, { role: "thumbnail" }],
        },
        {
            artifact_id: "pkg-conv-obj",
            kind: "reconstruction_package",
            created_at: "2026-12-14T22:44:04Z",
            parent_package_id: "pkg-root",
            root_package_id: "pkg-root",
            operation: "convert",
            job_id: "job-obj",
            files: [{ role: "model_obj" }],
        },
        {
            artifact_id: "pkg-conv-stl",
            kind: "reconstruction_package",
            created_at: "2026-12-14T21:38:54Z",
            parent_package_id: "pkg-root",
            root_package_id: "pkg-root",
            operation: "convert",
            job_id: "job-stl",
            files: [{ role: "model_stl" }],
        },
        // Orphan family whose root package is absent: one child has a thumbnail, one does not.
        {
            artifact_id: "pkg-orph-nothumb",
            kind: "reconstruction_package",
            created_at: "2026-12-14T22:50:00Z",
            parent_package_id: "pkg-missing-root",
            root_package_id: "pkg-missing-root",
            operation: "convert",
            job_id: "job-orph-1",
            files: [{ role: "model_obj" }],
        },
        {
            artifact_id: "pkg-orph-thumb",
            kind: "reconstruction_package",
            created_at: "2026-12-14T22:49:00Z",
            parent_package_id: "pkg-missing-root",
            root_package_id: "pkg-missing-root",
            operation: "retopology",
            topology: "quad",
            job_id: "job-orph-2",
            files: [{ role: "model_fbx" }, { role: "thumbnail" }],
        },
    ];

    const openedJobResults = [];
    const h = createReconstructHarness({
        list_artifacts: async (args) => ({
            success: true,
            data: { artifacts: args.kind === "reconstruction_package" ? pkgArtifacts : [] },
        }),
        list_jobs: async () => ({ success: true, data: { jobs: [] } }),
        job_result: async (args) => {
            openedJobResults.push(args.job_id);
            return {
                success: true,
                data: {
                    job_id: args.job_id,
                    result_artifact_id: "pkg-root",
                    result_available: true,
                    result_kind: "reconstruction_package",
                    package: {
                        artifact_id: "pkg-root",
                        root_package_id: "pkg-root",
                        thumbnail_artifact_id: "pkg-root",
                        asset_roles: ["model_glb"],
                        asset_sizes: { model_glb: 1200000 },
                        resolved_import_role: "model_glb",
                    },
                },
            };
        },
    });

    const galleryGrid = h.get("gallery-grid");
    const parsedItems = () => {
        const out = [];
        const re = /<div class="gallery-item[^"]*"\s+data-id="([^"]+)"\s+data-kind="([^"]*)"(?:\s+data-job-id="([^"]*)")?/g;
        let m;
        while ((m = re.exec(galleryGrid.innerHTML || "")) !== null) {
            const el = new h.context.Element("div");
            el.classList.add("gallery-item");
            el.dataset = { id: m[1], kind: m[2] };
            if (m[3]) el.dataset.jobId = m[3];
            out.push(el);
        }
        return out;
    };
    galleryGrid.querySelectorAll = (sel) => {
        if (sel !== ".gallery-item") return [];
        galleryGrid._renderedItems = parsedItems();
        return galleryGrid._renderedItems;
    };

    h.run(`
        Object.assign(el, { galleryGrid: document.getElementById("gallery-grid"), galleryFilter: { value: "all" } });
    `);

    await h.run("loadGallery()");

    const html = galleryGrid.innerHTML;
    assert.equal((html.match(/class="gallery-item /g) || []).length, 2, "Should render 1 card per root/orphan family instead of blank child cards");
    assert.doesNotMatch(html, /gallery-thumb-stub/, "No blank 3D stub cards should render when family thumbnail exists");
    assert.match(html, /src="\/blob\/pkg-root\/thumbnail\?thumb=512"/);
    assert.match(html, /3D · GLB · \+3 variants/);
    assert.match(html, /src="\/blob\/pkg-orph-thumb\/thumbnail\?thumb=512"/);
    assert.match(html, /3D · Quad FBX · \+1 variant\b/);

    await galleryGrid._renderedItems[1].fire("click");
    await new Promise(r => setImmediate(r));
    assert.deepEqual(openedJobResults, ["job-root"]);
    assert.match(h.get("reconstruct-result-meta").innerHTML, /pkg-root/);
});

test("Round 4 regression guards: skip preprocessed_image auto-open, suppress auto-open during active tracking, THREE.Group wrapper preserves root transform, and fallback thumb retries 503", async () => {
    // 1. THREE.Group wrapper preserves root.position and grounds wrapper.position onto Y=0.
    const wrapperPositions = [];
    const rootPosCalls = [];
    const createdRoot = {
        scale: { multiplyScalar() {} },
        position: { set(x, y, z) { rootPosCalls.push([x, y, z]); } },
        traverse() {},
    };
    class MockGroup {
        constructor() {
            this.children = [];
            this.scale = { multiplyScalar() {} };
            this.position = { set(x, y, z) { wrapperPositions.push([x, y, z]); } };
        }
        add(c) { this.children.push(c); }
        traverse(fn) {
            fn(this);
            for (const c of this.children) c.traverse(fn);
        }
    }
    const gWin = { devicePixelRatio: 1, requestAnimationFrame() { return 1; }, cancelAnimationFrame() {} };
    const gCtx = vm.createContext({ window: gWin, URL: { createObjectURL: () => "blob:test", revokeObjectURL() {} }, atob, console });
    gWin.RookThree = {
        THREE: {
            Group: MockGroup,
            WebGLRenderer: class { constructor() { this.domElement = {}; } setPixelRatio() {} setSize() {} render() {} clear() {} },
            Scene: class { add() {} remove() {} },
            PerspectiveCamera: class { constructor() { this.position = { set() {} }; } updateProjectionMatrix() {} },
            HemisphereLight: class {},
            DirectionalLight: class { constructor() { this.position = { set() {} }; } },
            GridHelper: class { constructor() { this.position = {}; } },
            MeshStandardMaterial: class { dispose() {} },
            Box3: class {
                constructor() { this.min = { x: -0.5, y: -0.4, z: -0.5 }; }
                setFromObject() { return this; }
                getSize(v) { v.x = 1; v.y = 0.8; v.z = 1; }
                getCenter(v) { v.x = 0.2; v.y = 0.1; v.z = -0.3; }
                getBoundingSphere(s) { s.radius = 0.9; }
            },
            Vector3: class {},
            Sphere: class {},
            LoadingManager: class { setURLModifier() {} },
        },
        OrbitControls: class { constructor() { this.target = { set() {} }; } update() {} },
        GLTFLoader: class { loadAsync() { return Promise.resolve({ scene: createdRoot }); } },
    };
    vm.runInContext(fs.readFileSync(path.join(resourcesDir, "reconstruct-viewer.js"), "utf8"), gCtx);
    const insp = gWin.RookReconstructViewer.createInspector({ clientWidth: 320, clientHeight: 240, appendChild() {} });
    await insp.loadPackage({ artifact_id: "pkg-fbx", asset_roles: ["model_glb"], asset_sizes: { model_glb: 1000 } });
    assert.equal(rootPosCalls.length, 0, "Wrapped child root transform must not be overwritten");
    assert.equal(wrapperPositions.length, 1);
    assert.ok(wrapperPositions[0][1] > 0.6);

    // 2. onEnter skips preprocessed_image/remove_background jobs.
    let jobResultCalls = [];
    const h = createReconstructHarness({
        models: async () => ({
            success: true,
            data: { models: [{ model_id: "tripo/v3.1/text-to-model", display_name: "Tripo T3D", provider: "tripo", input: { mode: "text_only" } }] },
        }),
        list_jobs: async () => ({
            success: true,
            data: {
                jobs: [
                    {
                        job_id: "j-bg", state: "complete", stage: "complete", provider: "tripo",
                        model_id: "bria/rmbg", operation: "remove_background",
                        result_kind: "preprocessed_image", result_artifact_id: "img-bg", result_available: true,
                    },
                    {
                        job_id: "j-3d", state: "complete", stage: "complete", provider: "tripo",
                        model_id: "tripo/v3.1/text-to-model", operation: "text_to_model",
                        result_kind: "reconstruction_package", root_package_id: "pkg-3d", result_artifact_id: "pkg-3d", result_available: true,
                        primary_format: "GLB", primary_asset_bytes: 2000000, thumbnail_artifact_id: "pkg-3d",
                    },
                ],
            },
        }),
        job_result: async (args) => {
            jobResultCalls.push(args.job_id);
            return {
                success: true,
                data: {
                    job_id: args.job_id,
                    result_artifact_id: "pkg-3d",
                    result_available: true,
                    result_kind: "reconstruction_package",
                    package: {
                        artifact_id: "pkg-3d",
                        root_package_id: "pkg-3d",
                        asset_roles: ["model_glb"],
                        asset_sizes: { model_glb: 2000000 },
                        resolved_import_role: "model_glb",
                    },
                },
            };
        },
    });
    h.run("switchView = (v) => { window.__switchedTo = v; };");
    await h.run("Reconstruct.onEnter()");
    await new Promise(r => setImmediate(r));
    assert.deepEqual(jobResultCalls, ["j-3d"], "onEnter must skip preprocessed_image and open the 3D package job");
    assert.equal(h.run("window.__switchedTo || null"), null);

    // 3. onEnter skips auto-open while an active submit/poll is in flight, and fallback image retries cold 503 thumbnails.
    let activeJobResultCalls = [];
    let releaseSubmit;
    const h2 = createReconstructHarness({
        models: async () => ({
            success: true,
            data: { models: [{ model_id: "tripo/v3.1/text-to-model", display_name: "Tripo T3D", provider: "tripo", input: { mode: "text_only" } }] },
        }),
        list_jobs: async () => ({
            success: true,
            data: {
                jobs: [
                    {
                        job_id: "j-old-3d", state: "complete", stage: "complete", provider: "tripo",
                        model_id: "tripo/v3.1/text-to-model", operation: "text_to_model",
                        result_kind: "reconstruction_package", root_package_id: "pkg-old", result_artifact_id: "pkg-old", result_available: true,
                        primary_format: "GLB", primary_asset_bytes: 2000000, thumbnail_artifact_id: "pkg-old",
                    },
                ],
            },
        }),
        job_result: async (args) => {
            activeJobResultCalls.push(args.job_id);
            return { success: true, data: { job_id: args.job_id, result_artifact_id: "pkg-old", result_available: true, result_kind: "reconstruction_package", package: { artifact_id: "pkg-old", asset_roles: ["model_glb"], asset_sizes: { model_glb: 2000000 }, resolved_import_role: "model_glb" } } };
        },
        submit_job: () => new Promise(resolve => { releaseSubmit = resolve; }),
    });
    await h2.run("Reconstruct.onEnter()");
    await new Promise(r => setImmediate(r));
    const t3dBtn2 = h2.get("reconstruct-mode-radios").children.find(b => b.dataset.mode === "t3d");
    await t3dBtn2.fire("click");
    h2.get("reconstruct-prompt").value = "minimal chair";
    activeJobResultCalls = [];
    const submitPromise = h2.get("reconstruct-submit-btn").fire("click");
    await h2.run("Reconstruct.onEnter()");
    assert.deepEqual(activeJobResultCalls, [], "onEnter must not auto-open old package while submit/poll is actively tracking");
    releaseSubmit({ success: false, error: { code: "cancelled", message: "done" } });
    await submitPromise;

    let scheduledRetries = 0;
    h2.context.setTimeout = () => { scheduledRetries++; return scheduledRetries; };
    const fbImg = h2.get("reconstruct-viewer-fallback-img");
    fbImg.setAttribute("src", "/blob/pkg-3d/thumbnail?thumb=512");
    fbImg.classList.remove("hidden");
    fbImg.isConnected = true;
    h2.run('attachThumbRetry(document.getElementById("reconstruct-viewer-fallback-img"), () => { window.__fbExhausted = true; })');
    await fbImg.fire("error");
    assert.equal(scheduledRetries, 1);
    assert.equal(fbImg.classList.contains("hidden"), false, "First cold-thumbnail 503 error must schedule retry instead of hiding");
});

test("Astra Round 2 regression guards: per-package inFlightPostprocess survives reopen, Gallery family populates variant strip outside list_jobs, and null queue thumbnail_artifact_id stays stubbed", async () => {
    // 1. Medium #1 + Low #11: Duplicate postprocess_job blocked across reopen while in-flight, and null thumbnail_artifact_id stays stubbed.
    let resolvePostprocess;
    let postprocessCalls = 0;
    const h = createReconstructHarness({
        list_jobs: async () => ({
            success: true,
            data: {
                jobs: [
                    {
                        job_id: "job-pp-src",
                        state: "complete",
                        stage: "complete",
                        provider: "tripo",
                        model_id: "tripo/v3.1/text-to-model",
                        operation: "text_to_model",
                        result_kind: "reconstruction_package",
                        root_package_id: "pkg-pp",
                        result_artifact_id: "pkg-pp",
                        result_available: true,
                        primary_format: "GLB",
                        primary_asset_bytes: 2048,
                        thumbnail_artifact_id: "pkg-pp",
                    },
                    {
                        job_id: "job-nothumb",
                        state: "complete",
                        stage: "complete",
                        provider: "tripo",
                        model_id: "tripo/v3.1/text-to-model",
                        operation: "text_to_model",
                        result_kind: "reconstruction_package",
                        root_package_id: "pkg-nothumb",
                        result_artifact_id: "pkg-nothumb",
                        result_available: true,
                        primary_format: "STL",
                        primary_asset_bytes: 1024,
                        thumbnail_artifact_id: null,
                    },
                ],
            },
        }),
        job_result: async (args) => ({
            success: true,
            data: {
                job_id: args.job_id,
                result_artifact_id: "pkg-pp",
                result_available: true,
                result_kind: "reconstruction_package",
                package: {
                    artifact_id: "pkg-pp",
                    root_package_id: "pkg-pp",
                    thumbnail_artifact_id: "pkg-pp",
                    asset_roles: ["model_glb"],
                    asset_sizes: { model_glb: 2048 },
                    resolved_import_role: "model_glb",
                },
            },
        }),
        postprocess_job: () => {
            postprocessCalls++;
            return new Promise((resolve) => {
                resolvePostprocess = resolve;
            });
        },
        job_status: async (args) => ({
            success: true,
            data: { job_id: args.job_id, state: "complete", stage: "complete" },
        }),
    });

    await h.run("Reconstruct.onEnter()");
    await new Promise(r => setImmediate(r));

    const queueHtml = h.get("reconstruct-jobs-list").innerHTML;
    assert.doesNotMatch(queueHtml, /\/blob\/pkg-nothumb\/thumbnail/, "Explicit null thumbnail_artifact_id in Queue must not fall back to result_artifact_id");
    assert.match(queueHtml, /\/blob\/pkg-pp\/thumbnail/);
    assert.equal((queueHtml.match(/class="reconstruct-queue-thumb"/g) || []).length, 1);

    // Reopen pkg-pp via queue click and start retopology
    const clickOpenPp = async () => {
        const fakeBtn = new h.context.Element("button");
        fakeBtn.classList.add("reconstruct-queue-open");
        fakeBtn.dataset.id = "job-pp-src";
        await h.get("reconstruct-jobs-list").fire("click", { target: fakeBtn });
        await new Promise(r => setImmediate(r));
    };

    await clickOpenPp();
    h.get("reconstruct-retopo-faces").value = "6000";
    const firstPpPromise = h.get("reconstruct-retopo-btn").fire("click");
    await new Promise(r => setImmediate(r));
    assert.equal(postprocessCalls, 1);
    assert.equal(h.get("reconstruct-retopo-btn").disabled, true);

    // Reopen the same package while postprocess_job is still pending
    await clickOpenPp();
    assert.equal(h.get("reconstruct-retopo-btn").disabled, true, "Reopening same source package while postprocess is in-flight must keep button disabled");
    await h.get("reconstruct-retopo-btn").fire("click");
    assert.equal(postprocessCalls, 1, "Second click after reopen must not submit duplicate postprocess_job");

    resolvePostprocess({ success: true, data: { job_id: "job-pp-child", state: "queued" } });
    await firstPpPromise;
    await new Promise(r => setImmediate(r));
    assert.equal(h.get("reconstruct-retopo-btn").disabled, false);

    // 2. Medium #3: Older Gallery family outside 50-job list_jobs populates variant strip.
    const oldArtifacts = [
        {
            artifact_id: "pkg-old-root",
            kind: "reconstruction_package",
            created_at: "2026-12-10T10:00:00Z",
            parent_package_id: null,
            root_package_id: "pkg-old-root",
            operation: "text_to_model",
            topology: "triangle",
            job_id: "job-old-root",
            files: [{ role: "model_glb" }, { role: "thumbnail" }],
        },
        {
            artifact_id: "pkg-old-retopo",
            kind: "reconstruction_package",
            created_at: "2026-12-10T10:05:00Z",
            parent_package_id: "pkg-old-root",
            root_package_id: "pkg-old-root",
            operation: "retopology",
            topology: "quad",
            job_id: "job-old-retopo",
            files: [{ role: "model_fbx" }],
        },
    ];
    const hGal = createReconstructHarness({
        list_artifacts: async (args) => ({
            success: true,
            data: { artifacts: args.kind === "reconstruction_package" ? oldArtifacts : [] },
        }),
        list_jobs: async () => ({ success: true, data: { jobs: [] } }),
        job_result: async (args) => ({
            success: true,
            data: {
                job_id: args.job_id,
                result_artifact_id: "pkg-old-root",
                result_available: true,
                result_kind: "reconstruction_package",
                package: {
                    artifact_id: "pkg-old-root",
                    root_package_id: "pkg-old-root",
                    thumbnail_artifact_id: "pkg-old-root",
                    asset_roles: ["model_glb"],
                    asset_sizes: { model_glb: 1200000 },
                    resolved_import_role: "model_glb",
                },
            },
        }),
    });
    const galGrid = hGal.get("gallery-grid");
    galGrid.querySelectorAll = (sel) => {
        if (sel !== ".gallery-item") return [];
        const items = [];
        const tagRe = /<div class="gallery-item[^"]*"\s+(data-id=[^>]*)>/g;
        let m;
        while ((m = tagRe.exec(galGrid.innerHTML || "")) !== null) {
            const attrs = m[1];
            const idM = /data-id="([^"]+)"/.exec(attrs);
            const kindM = /data-kind="([^"]*)"/.exec(attrs);
            const jobM = /data-job-id="([^"]*)"/.exec(attrs);
            const rootM = /data-root-id="([^"]*)"/.exec(attrs);
            const item = new hGal.context.Element("div");
            item.classList.add("gallery-item");
            item.dataset = { id: idM ? idM[1] : "", kind: kindM ? kindM[1] : "" };
            if (jobM && jobM[1]) item.dataset.jobId = jobM[1];
            if (rootM && rootM[1]) item.dataset.rootId = rootM[1];
            items.push(item);
        }
        galGrid._renderedItems = items;
        return items;
    };
    hGal.run(`Object.assign(el, { galleryGrid: document.getElementById("gallery-grid"), galleryFilter: { value: "all" } });`);
    await hGal.run("loadGallery()");
    assert.equal(galGrid._renderedItems.length, 1);
    await galGrid._renderedItems[0].fire("click");
    await new Promise(r => setImmediate(r));
    const stripHtml = hGal.get("reconstruct-variant-strip").innerHTML;
    assert.match(stripHtml, /job-old-root/);
    assert.match(stripHtml, /job-old-retopo/, "Older Gallery family variants outside list_jobs must render in variant strip");
});

test("Astra Round 3 regression guards: cancelQueueJob renders cancellation_requested, complete, and local_stop_only accurately", async () => {
    let nextCancelResponse = { job_id: "j-req", state: "cancellation_requested", local_stop_only: false };
    const h = createReconstructHarness({
        list_jobs: async () => ({
            success: true,
            data: {
                jobs: [
                    {
                        job_id: "j-req",
                        state: "running",
                        stage: "polling",
                        provider: "fal",
                        model_id: "fal-ai/hunyuan-3d/v3.1/rapid/image-to-3d",
                        operation: "image_to_3d",
                    },
                ],
            },
        }),
        cancel_job: async () => ({ success: true, data: nextCancelResponse }),
    });
    h.context.window.confirm = () => true;

    await h.run("Reconstruct.onEnter()");
    await new Promise(r => setImmediate(r));

    const clickCancel = async () => {
        const btn = new h.context.Element("button");
        btn.classList.add("reconstruct-queue-cancel");
        btn.dataset.id = "j-req";
        await h.get("reconstruct-jobs-list").fire("click", { target: btn });
        await new Promise(r => setImmediate(r));
    };

    // 1. cancellation_requested must NOT claim "Reconstruction cancelled."
    nextCancelResponse = { job_id: "j-req", state: "cancellation_requested", local_stop_only: false };
    await clickCancel();
    const pendingText = h.get("reconstruct-status-message").textContent;
    assert.doesNotMatch(pendingText, /Reconstruction cancelled\./);
    assert.match(pendingText, /Cancellation requested/i);

    // 2. complete must report already completed
    nextCancelResponse = { job_id: "j-req", state: "complete", local_stop_only: false };
    await clickCancel();
    assert.match(h.get("reconstruct-status-message").textContent, /already completed/i);

    // 3. local_stop_only must report local tracking stopped
    nextCancelResponse = { job_id: "j-req", state: "cancelled", local_stop_only: true };
    await clickCancel();
    assert.match(h.get("reconstruct-status-message").textContent, /Local tracking stopped/i);
});

test("renderModelOptions renders kind:'string' descriptors (e.g. texture_prompt) as textarea and honors ignored_when", async () => {
    const h = createReconstructHarness({
        models: async () => ({
            success: true,
            data: {
                models: [{
                    model_id: "fal-ai/meshy/v6/image-to-3d",
                    provider: "fal",
                    display_name: "Meshy v6",
                    supports_multi_view: false,
                    input: { mode: "single_image", text_only: false },
                    prompt: { supported: true, required: false, kind: "texture" },
                    options: [
                        { key: "should_texture", label: "Generate Texture", kind: "boolean", default: true },
                        {
                            key: "texture_prompt",
                            label: "Texture Prompt",
                            kind: "string",
                            ignored_when: { key: "should_texture", equals: false }
                        }
                    ]
                }]
            }
        }),
        list_artifacts: async () => ({
            success: true,
            data: {
                artifacts: [{
                    artifact_id: "art-src-1",
                    kind: "imported_image",
                    files: [{ role: "image", mime_type: "image/png" }]
                }]
            }
        }),
        submit_job: async () => ({
            success: true,
            data: { job_id: "job-meshy-1", state: "queued" }
        })
    });

    await h.run("Reconstruct.onEnter()");
    await new Promise(r => setImmediate(r));
    h.run("Reconstruct.presetSource({ artifact_id: 'art-src-1', kind: 'imported_image', files: [{ role: 'image', mime_type: 'image/png' }] }, 'image')");
    await new Promise(r => setImmediate(r));

    const dyn = h.get("reconstruct-dynamic-options");
    const inputs = [];
    const collect = (node) => {
        if (node.id && String(node.id).startsWith("reconstruct-opt-")) inputs.push(node);
        (node.children || []).forEach(collect);
    };
    collect(dyn);

    const texToggle = inputs.find(i => i.id === "reconstruct-opt-should_texture");
    const texPrompt = inputs.find(i => i.id === "reconstruct-opt-texture_prompt");
    assert.ok(texToggle && texPrompt, "Expected should_texture and texture_prompt controls");
    assert.equal(texPrompt.tagName, "TEXTAREA");
    assert.notEqual(texPrompt.type, "number");
    assert.equal(texPrompt.disabled, false);

    // Verify multiline texture_prompt value survives submit and honors ignored_when
    texPrompt.value = "brushed bronze\nweathered patina";
    await texPrompt.fire("input");

    // Verify ignored_when disables & hides textarea and omits texture_prompt on submit when should_texture === false
    texToggle.checked = false;
    await texToggle.fire("change");
    assert.equal(texPrompt.disabled, true);
    assert.equal(texPrompt.parentNode.classList.contains("hidden"), true);
    await h.get("reconstruct-submit-btn").fire("click");
    const disabledSubmit = h.calls.filter(c => c.args.op === "submit_job").at(-1);
    assert.ok(disabledSubmit, "Expected disabled submit_job call");
    assert.equal(Object.prototype.hasOwnProperty.call(disabledSubmit.args.options || {}, "texture_prompt"), false);

    // Re-enable and verify submit payload carries multiline texture_prompt
    texToggle.checked = true;
    await texToggle.fire("change");
    assert.equal(texPrompt.disabled, false);
    assert.equal(texPrompt.parentNode.classList.contains("hidden"), false);
    await h.get("reconstruct-submit-btn").fire("click");
    const enabledSubmit = h.calls.filter(c => c.args.op === "submit_job").at(-1);
    assert.ok(enabledSubmit, "Expected enabled submit_job call");
    assert.equal(enabledSubmit.args.options.texture_prompt, "brushed bronze\nweathered patina");
});
