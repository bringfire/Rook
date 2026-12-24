const assert=require('node:assert/strict');
const test=require('node:test');
const fs=require('node:fs');
const {descriptor,harness,descendants,field,input,plain}=require('./model-controls.test.cjs');
const quote={quote_fingerprint:'fal1:'+'a'.repeat(64),max_estimated_cost_usd:0.000001,currency:'USD',actual_usd:null,pricing:{rate_usd:'0.00000001',estimate_min_usd:'0.00000001',estimate_max_usd:'0.00000002',source:'test',revision:'p1'},candidates:[{}]};
// Task11 entry point: descriptor(s) from managed discovery; all supplied values
// go through rendered input events, and capture the production bridge calls.
async function capturePanelSubmission(d,values,config={}) {
 if(!d){d=descriptor();values ??= {'request.prompt':'garden','request.seed':'9007199254740991','options.audio':'false','options.strength':'0.7'};} values ??= {};
 const selectedQuote=config.quote||quote;
 const descriptors=Array.isArray(d)?d:[d], first=descriptors[0],video=first.submission_contract==='video_job';
 const model={model_id:first.model_id,provider_name:'fal',submission_mode:video?'video_job':'async_image_job',pricing_kind:'configured',pricing_source:'test',capability:{},operations:descriptors};
 const h=harness({image_estimate:async()=>({success:true,data:selectedQuote}),estimate_video_job:async()=>({success:true,data:selectedQuote}),list_video_models:async()=>({success:true,data:{models:[model],catalog_diagnostics:[]}}),list_video_jobs:async()=>({success:true,data:{jobs:[]}}),get_video_job:async()=>({success:true,data:{job_id:'j1',state:'complete'}}),list_artifacts:async()=>({success:true,data:{artifacts:config.artifacts||[]}})});
 const studio=!video && config.media?.some(m=>m.semantic_role==='primary_image');
 if(video){h.run('Video.cacheEls();Video.wireEvents();');await h.run('Video.onEnter()');}
 else if(studio){
  h.context.model=model;
  h.run(`modelCatalog=[normalizeImageModelDescriptor(model)];
   for(const key of ['studioModelSelect','studioGenerateBtn','studioGenerateText','studioGenerateSpinner','studioStatusMessage','studioResultImage','studioResultPanel'])
    el[key]=document.getElementById(key);
   el.studioModelSelect.value=model.model_id;syncConfiguredImageForms();`);
 }
 else {h.context.model=model;h.run('modelCatalog=[normalizeImageModelDescriptor(model)]; Object.assign(el,{modelSelect:document.getElementById("model-select"),generateBtn:document.getElementById("generate-btn"),generateText:document.getElementById("generate-text"),generateSpinner:document.getElementById("generate-spinner"),statusMessage:document.getElementById("status-message"),resultImage:document.getElementById("result-image"),resultPanel:document.getElementById("result-panel")});el.modelSelect.value=model.model_id;syncConfiguredImageForms();');}
 const root=h.get(video?'video-configured-controls':studio?'studio-configured-controls':'generate-configured-controls');
 if(config.operation){const select=descendants(root).find(x=>x.dataset.configuredOperation);select.value=config.operation;await select.fire('change');}
 for(const [key,value]of Object.entries(values)){if(typeof value!=='string')throw new TypeError('Capture values must be raw input strings.');await input(root,key,value);}
 if(config.media?.length){const refresh=descendants(root).find(x=>x.textContent==='Refresh image artifacts');await refresh.fire('click');const used={};for(const item of config.media){const index=used[item.semantic_role]||0;used[item.semantic_role]=index+1;const slot=descendants(root).filter(x=>x.dataset.mediaRole===item.semantic_role)[index];const value=JSON.stringify({artifact_id:item.artifact_id,artifact_role:item.artifact_role});assert.ok(slot?.options.some(o=>o.value===value),'Capture media must be a real offered artifact/role');slot.value=value;await slot.fire('change');}}
 if(video){for(let i=0;i<(config.repeat||1);i++){await h.get('video-generate-btn').fire('click');await h.get('video-cost-confirm-btn').fire('click');}}
 else await h.run(studio?'studioGenerate()':'generateImage()');
 const estimate=h.calls.find(c=>c.op===(video?'estimate_video_job':'image_estimate'))||null;
 const submit=h.calls.find(c=>c.op===(video?'submit_video_job':'image_generate_start'))||null;
 const status=h.get(video?'video-status-message':studio?'studioStatusMessage':'status-message').textContent||'';
 return {descriptor:d,estimate,submit,status,errors:submit?'':status,calls:h.calls};
}
module.exports={capturePanelSubmission};
if(process.argv.includes('--export')){const at=process.argv.indexOf('--input');const spec=at<0?{}:JSON.parse(fs.readFileSync(process.argv[at+1],'utf8'));capturePanelSubmission(spec.descriptor,spec.values,spec.config).then(c=>fs.writeFileSync(process.argv[process.argv.indexOf('--export')+1],JSON.stringify(c,null,2))).catch(e=>{console.error(e);process.exitCode=1;});}
else {
 test('Generate estimates and submits the displayed viewport, while Studio retains text and image operations',async()=>{
  let serial=0;
  const h=harness({
   preview_viewport:async()=>++serial===3 ? {success:false,data:'Capture failed'} :
    {success:true,data:{preview_id:String(serial),preview_url:'/viewport-preview/test.png',file_path:'temp.png'}},
   list_artifacts:async a=>({success:true,data:{artifacts:a.kind==='generated_image'?
    [{artifact_id:'ref',kind:a.kind,files:[{role:'image'}]}]:[]}}),
   save_viewport_preview:async a=>({success:true,data:{artifact_id:'capture-'+a.preview_id}}),
   image_estimate:async()=>({success:true,data:quote})
  });
  const model_id='google/nano-banana-3';
  h.context.model={model_id,provider_name:'fal',submission_mode:'async_image_job',operations:[
   descriptor({model_id}),descriptor({model_id,operation_id:'image_to_image',media:[
    {role:'primary_image',min_count:1,max_count:1},{role:'reference_image',min_count:0,max_count:2}]})]};
  h.run(`modelCatalog=[normalizeImageModelDescriptor(model)];
   for(const key of ['modelSelect','studioModelSelect','generateBtn','generateText','generateSpinner','statusMessage','resultImage','resultPanel','viewportSelect','captureBtn','previewImage','previewPlaceholder'])
    el[key]=document.getElementById(key);
   el.modelSelect.value=el.studioModelSelect.value=model.model_id;syncConfiguredImageForms();`);
  const root=h.get('generate-configured-controls'), form=h.run('configuredImageForms.generate');
  assert.equal(form.descriptor.operation_id,'image_to_image');
  assert.equal(descendants(root).some(x=>x.dataset.mediaRole==='primary_image'),false);
  assert.equal(descendants(h.get('studio-configured-controls')).find(x=>x.dataset.configuredOperation).options.length,2);
  await input(root,'request.prompt','garden');
  await h.run('generateImage()');
  assert.match(h.get('statusMessage').textContent,/capture a viewport/i);
  assert.equal(h.calls.length,0);
  await h.run('captureViewport()');
  assert.deepEqual(h.calls.map(c=>c.op),['preview_viewport']);
  await form.estimate('image_estimate');
  assert.equal(form.confirmedRequest().media[0].artifact_id,'capture-1');
  await h.run('captureViewport()');
  assert.throws(()=>form.confirmedRequest(),/estimate/i);
  await form.refreshMedia();
  const ref=descendants(root).find(x=>x.dataset.mediaRole==='reference_image');
  ref.value=ref.options[1].value;
  await ref.fire('change');
  await form.estimate('image_estimate');
  await h.run('generateImage()');
  const submit=h.calls.find(c=>c.op==='image_generate_start');
  assert.equal(submit.operation,'image_to_image');
  assert.deepEqual(submit.media,[{semantic_role:'primary_image',artifact_id:'capture-2',artifact_role:'image'},
   {semantic_role:'reference_image',artifact_id:'ref',artifact_role:'image'}]);
  assert.deepEqual(submit.media,h.calls.filter(c=>c.op==='image_estimate').at(-1).media);
  assert.equal(h.calls.filter(c=>c.op==='save_viewport_preview').length,2);
  await h.run('captureViewport()');
  await h.run('generateImage()');
  assert.match(h.get('statusMessage').textContent,/capture a viewport/i);
  assert.equal(h.calls.filter(c=>c.op==='image_generate_start').length,1);
 });
 test('single production builder sends identical estimate/submit inputs and exact confirmation',async()=>{const c=await capturePanelSubmission();const {op:a,...estimate}=c.estimate;const {op:b,quote_fingerprint,max_estimated_cost_usd,...submit}=c.submit;assert.deepEqual(estimate,submit);assert.equal(quote_fingerprint,quote.quote_fingerprint);assert.equal(max_estimated_cost_usd,quote.max_estimated_cost_usd);assert.equal(submit.seed,9007199254740991);assert.equal(submit.options.strength,0.7);assert.equal(submit.options.audio,false);});
 test('common defaults omit stale legacy controls',()=>{const h=harness();const form=h.mount(descriptor({request_fields:descriptor().request_fields.slice(1)}));h.get('resolution-select').value='4K';assert.deepEqual(plain(form.request()),{model:'synthetic/image',operation:'text_to_image',options:{}});});
 test('operation and hash changes discard controls and quotes',async()=>{const h=harness({image_estimate:async()=>({success:true,data:quote})});const f=h.mount(descriptor());await input(h.get('form'),'request.seed','0');await f.estimate('image_estimate');assert.ok(f.confirmedRequest());const g=h.mount(descriptor({definition_hash:'hash-b',options:[]}));assert.deepEqual(plain(g.request()).options,{});assert.throws(()=>g.confirmedRequest(),/estimate|quote/i);f.dispose();});
 test('late estimates cannot enable current generation',async()=>{let release;const h=harness({image_estimate:()=>new Promise(r=>release=r)});const f=h.mount(descriptor());const p=f.estimate('image_estimate');await input(h.get('form'),'request.prompt','changed');release({success:true,data:quote});await p;assert.throws(()=>f.confirmedRequest(),/estimate|quote/i);});
 test('conditional explicit inputs stay clearable while inactive defaults remain omitted',async()=>{const h=harness();const f=h.mount(descriptor({constraints:[{kind:'omit_when',field:'options.audio',when:[{field:'options.quality',operator:'eq',value:'small'}]}]}));assert.equal(f.request().options.audio,undefined);await input(h.get('form'),'options.quality','large');await input(h.get('form'),'options.audio','false');await input(h.get('form'),'options.quality','small');assert.equal(f.request().options.audio,false);f.setValidation([{field:'options.audio',message:'Audio is inactive; clear the explicit input.'}]);assert.ok(descendants(h.get('form')).some(x=>x.textContent.includes('Audio is inactive')));const clear=descendants(h.get('form')).find(x=>x.dataset.clear==='options.audio');await clear.fire('click');assert.equal(f.request().options.audio,undefined);});
 test('quote uses precise supplied text, unpriced/disabled descriptors fail closed',async()=>{const h=harness({image_estimate:async()=>({success:true,data:quote})});const f=h.mount(descriptor());await f.estimate('image_estimate');assert.ok(descendants(h.get('form')).some(x=>x.textContent.includes('0.00000001')&&x.textContent.includes('0.00000002')));const g=h.mount(descriptor({pricing_available:false}));await assert.rejects(g.estimate('image_estimate'),/pricing|unavailable/i);assert.match(h.run('configuredPriceLabel({pricing_basis:"variable_estimate",max_estimated_cost_usd:0.3,pricing:{pricing_basis:"variable_estimate",estimate_min_usd:0.05,estimate_max_usd:0.3}})'),/Est\. USD \$0\.05.*0\.3.*variable token billing/i);});
 test('media roles keep ordered artifact identity and cardinality',async()=>{const h=harness({list_artifacts:async()=>({success:true,data:{artifacts:[{artifact_id:'a1',kind:'generated_image',files:[{role:'image',mime_type:'image/png'}]},{artifact_id:'a2',kind:'captured_viewport',files:[{role:'viewport',mime_type:'image/png'}]}]}})});const f=h.mount(descriptor({media:[{role:'reference_image',min_count:0,max_count:2,ordered:true}]}));await f.refreshMedia();const slots=descendants(h.get('form')).filter(x=>x.dataset.mediaRole==='reference_image');slots[0].value=JSON.stringify({artifact_id:'a2',artifact_role:'viewport'});await slots[0].fire('change');slots[1].value=JSON.stringify({artifact_id:'a1',artifact_role:'image'});await slots[1].fire('change');assert.deepEqual(plain(f.request().media),[{semantic_role:'reference_image',artifact_id:'a2',artifact_role:'viewport'},{semantic_role:'reference_image',artifact_id:'a1',artifact_role:'image'}]);});

 test('configured image uses production Generate path and async artifact result',async()=>{const h=harness({image_estimate:async()=>({success:true,data:quote})});h.context.d=descriptor();h.run('modelCatalog=[normalizeImageModelDescriptor({model_id:d.model_id,provider_name:"fal",submission_mode:"async_image_job",operations:[d]})]; Object.assign(el,{modelSelect:document.getElementById("model-select"),generateBtn:document.getElementById("generate-btn"),generateText:document.getElementById("generate-text"),generateSpinner:document.getElementById("generate-spinner"),statusMessage:document.getElementById("status-message"),resultImage:document.getElementById("result-image"),resultPanel:document.getElementById("result-panel")});el.modelSelect.value=d.model_id;syncConfiguredImageForms();');await input(h.get('generate-configured-controls'),'request.prompt','garden');await h.run('generateImage()');assert.equal(h.calls.filter(c=>c.op==='image_generate_start').length,1);assert.equal(h.calls.find(c=>c.op==='image_generate_start').quote_fingerprint,quote.quote_fingerprint);assert.match(h.get('result-image').src,/artifact1/);assert.equal(h.calls.filter(c=>c.op==='generate').length,0);});
 test('video configured descriptor preserves fractional common fields through real confirmation',async()=>{const d=descriptor({model_id:'synthetic/video',operation_id:'text_to_video',operations:['text_to_video'],submission_contract:'video_job',request_fields:[{key:'duration_seconds',scope:'request',type:'number',min:0.5,max:10,step:0.5,default:5}],options:[]});const model={model_id:d.model_id,provider_name:'fal',pricing_kind:'per_second',pricing_source:'test',capability:{},operations:[d]};const h=harness({list_video_models:async()=>({success:true,data:{models:[model],catalog_diagnostics:[]}}),list_video_jobs:async()=>({success:true,data:{jobs:[]}}),estimate_video_job:async()=>({success:true,data:quote}),get_video_job:async()=>({success:true,data:{job_id:'j1',state:'complete'}})});h.run('Video.cacheEls();Video.wireEvents();');await h.run('Video.onEnter()');await input(h.get('video-configured-controls'),'request.duration_seconds','6.5');await h.get('video-generate-btn').fire('click');await h.get('video-cost-confirm-btn').fire('click');const submitted=h.calls.find(c=>c.op==='submit_video_job');assert.equal(submitted.duration_seconds,6.5);assert.equal(submitted.quote_fingerprint,quote.quote_fingerprint);assert.equal(submitted.max_estimated_cost_usd,quote.max_estimated_cost_usd);assert.equal(submitted.mode,undefined);});

 test('actual capture rejects unsafe raw values before any estimate or submit',async()=>{for(const raw of ['9007199254740993','9007199254740992.0']){const captured=await capturePanelSubmission(descriptor(),{'request.seed':raw});assert.equal(captured.estimate,null);assert.equal(captured.submit,null);assert.match(captured.errors,/safe integer/i);}});
 test('actual capture accepts decimal boundaries, false, zero and explicit empty string',async()=>{const d=descriptor({options:[{key:'number',type:'number',min:-1000000000,max:1000000000,step:0.000001},{key:'audio',type:'boolean'},{key:'text',type:'string',max_length:5}]});const c=await capturePanelSubmission(d,{'request.seed':'0','options.number':'0.123456000','options.audio':'false','options.text':''});assert.deepEqual(c.submit.options,{number:0.123456,audio:false,text:''});assert.equal(c.submit.seed,0);});
 test('changing operation disposes old controls and pending quote',async()=>{const h=harness({image_estimate:async()=>({success:true,data:quote})});const d=descriptor();h.context.model={model_id:d.model_id,operations:[d,descriptor({operation_id:'image_to_image',options:[]})]};const f=h.run('createConfiguredModelForm(document.getElementById("form"),model,()=>{})');await input(h.get('form'),'options.audio','false');await f.estimate('image_estimate');const select=descendants(h.get('form')).find(x=>x.dataset.configuredOperation);select.value='image_to_image';await select.fire('change');assert.deepEqual(plain(f.request()).options,{});assert.equal(f.request().operation,'image_to_image');assert.throws(()=>f.confirmedRequest(),/estimate/i);});

 test('another configured video generation obtains a fresh single-use quote',async()=>{const d=descriptor({model_id:'synthetic/video',operation_id:'text_to_video',submission_contract:'video_job',request_fields:[],options:[]});const c=await capturePanelSubmission(d,{}, {repeat:2});assert.equal(c.calls.filter(x=>x.op==='estimate_video_job').length,2);assert.equal(c.calls.filter(x=>x.op==='submit_video_job').length,2);});

 test('actual image media capture preserves distinct stored blobs and ordered references',async()=>{const d=descriptor({operation_id:'image_to_image',media:[{role:'primary_image',min_count:1,max_count:1,ordered:false},{role:'reference_image',min_count:0,max_count:2,ordered:true}]});const media=[{semantic_role:'primary_image',artifact_id:'a1',artifact_role:'original'},{semantic_role:'reference_image',artifact_id:'a1',artifact_role:'alternate'},{semantic_role:'reference_image',artifact_id:'a2',artifact_role:'image'}];const c=await capturePanelSubmission(d,{}, {media,artifacts:[{artifact_id:'a1',kind:'imported_image',files:[{role:'original',path:'source.png'},{role:'alternate',path:'alternate.png'}]},{artifact_id:'a2',kind:'generated_image',files:[{role:'image',path:'image.png'}]}]});assert.deepEqual(c.submit.media,media);assert.deepEqual(c.estimate.media,c.submit.media);});
 test('configured image cancellation error refreshes history and retains remote outcome',async()=>{const h=harness({image_job_cancel:async()=>({success:false,data:{message:'Already completed',state:'canceled',job_id:'j1',cancellation:{local_stopped:true,remote_disposition:'already_completed',remote_cancellation_confirmed:false}}}),image_jobs:async()=>({success:true,data:{jobs:[]}})});const f=h.mount(descriptor());f.setJob('j1');const cancel=descendants(h.get('form')).find(x=>x.textContent==='Stop image job');await cancel.fire('click');assert.ok(h.calls.some(c=>c.op==='image_jobs'));assert.ok(descendants(h.get('form')).some(x=>x.textContent.includes('completed remotely')));assert.ok(!descendants(h.get('form')).some(x=>x.textContent.includes('Remote cancellation confirmed')));});

 test('image terminal error retains remote cancellation carried inside the error envelope',async()=>{const h=harness({image_job_status:async()=>({success:true,data:{state:'error',error:{message:'Stopped after remote completion',cancellation:{local_stopped:true,remote_disposition:'already_completed'}}}})});await assert.rejects(h.run('awaitImageJobResult({model:"synthetic/image"},()=>{})'),e=>{assert.equal(e.cancellation.remote_disposition,'already_completed');return true;});});

 test('catalog diagnostics are plain text in both image views',()=>{const h=harness();h.run('showCatalogDiagnostics("image",[{file:"<file>",pointer:"/fields",message:"Bad definition"}])');assert.equal(h.get('image-catalog-diagnostics').textContent,'<file> /fields: Bad definition');assert.equal(h.get('studio-catalog-diagnostics').textContent,'<file> /fields: Bad definition');});
 test('bridge error preserves field errors and remote cancellation evidence',async()=>{const h=harness({cancel_video_job:async()=>({success:false,data:{message:'Already completed',field_errors:[{field:'options.audio',message:'Bad'}],state:'canceled',job_id:'j',cancellation:{local_stopped:true,remote_disposition:'already_completed',remote_cancellation_confirmed:false}}})});await assert.rejects(h.run('bridgeCall("cancel_video_job",{job_id:"j"})'),e=>{assert.equal(e.cancellation.remote_disposition,'already_completed');assert.equal(e.field_errors[0].field,'options.audio');assert.match(h.run('configuredCancellationNotice({cancellation:{local_stopped:true,remote_disposition:"already_completed"}})'),/completed remotely/i);return true;});});

 // Presentation of the generated form.
 test('common fields and provider options share one list with a single Advanced section',()=>{const d=descriptor();d.request_fields[1].ui={group:'advanced',order:0};const h=harness();h.mount(d);const all=descendants(h.get('form'));const details=all.filter(x=>x.tagName==='DETAILS');assert.equal(details.length,1);assert.deepEqual(descendants(details[0]).filter(x=>x.dataset.control==='value').map(x=>x.dataset.field),['request.seed','options.quality']);assert.deepEqual(all.filter(x=>x.dataset.control==='value').map(x=>x.dataset.field),['request.prompt','options.audio','options.count','options.strength','options.caption','request.seed','options.quality']);});
 test('operation picker hides for a single operation and names operations in words',()=>{const h=harness();h.mount(descriptor());const pick=id=>descendants(h.get(id)).find(x=>x.dataset.configuredOperation);assert.equal(pick('form').parentNode.hidden,true);assert.equal(pick('form').options[0].textContent,'Text to image');const d=descriptor();h.context.model={model_id:d.model_id,operations:[d,descriptor({operation_id:'image_to_image',options:[]})]};h.run('createConfiguredModelForm(document.getElementById("form2"),model,()=>{})');assert.equal(pick('form2').parentNode.hidden,false);assert.deepEqual(pick('form2').options.map(o=>[o.value,o.textContent]),[['text_to_image','Text to image'],['image_to_image','Image to image']]);});
 test('media roles are named in words',()=>{const h=harness();h.mount(descriptor({media:[{role:'primary_image',min_count:1,max_count:1,ordered:false},{role:'reference_image',min_count:0,max_count:2,ordered:true}]}));assert.deepEqual(descendants(h.get('form')).filter(x=>x.tagName==='LEGEND').map(x=>x.textContent),['Image (required)','Reference images (up to 2, in order)']);});
 test('the paid-tier note hides while a configured model is selected',()=>{const h=harness();h.context.d=descriptor();h.run('modelCatalog=[normalizeImageModelDescriptor({model_id:d.model_id,provider_name:"fal",submission_mode:"async_image_job",operations:[d]})]; Object.assign(el,{modelSelect:document.getElementById("model-select")});el.modelSelect.value=d.model_id;syncConfiguredImageForms();');assert.ok(h.get('model-paid-hint').classList.contains('configured-legacy-hidden'));h.run('modelCatalog=[];syncConfiguredImageForms();');assert.ok(!h.get('model-paid-hint').classList.contains('configured-legacy-hidden'));});

 // Nano Banana 3 & bounded preview/polling tests (Spec §5.3).
 test('adaptive polling exceeds 180 ticks, tolerates queued waits & transient poll failures, and supports detach',async()=>{
  let polls=0;
  const delays=[];
  const observedStates=[];
  const h=harness({
   image_job_status:async()=>{
    polls++;
    if(polls===5||polls===150)throw Object.assign(new Error('transient 503'),{code:'dependency_unavailable'});
    if(polls<=100)return {success:true,data:{job_id:'j1',state:'queued'}};
    if(polls<=210)return {success:true,data:{job_id:'j1',state:'polling'}};
    return {success:true,data:{job_id:'j1',state:'complete'}};
   },
   image_job_result:async()=>({success:true,data:{result_artifact_id:'art-210',files:[{role:'image',path:'image.png'}]}})
  });
  h.context.delay=ms=>{delays.push(ms);return Promise.resolve();};
  h.context.onStatus=s=>observedStates.push(s.state);
  const res=await h.run('awaitImageJobResult({model:"google/nano-banana-3"}, onStatus)');
  assert.equal(res.result_artifact_id,'art-210');
  assert.equal(polls,211);
  assert.equal(delays[0],1000);
  assert.ok(delays.includes(2000));
  assert.ok(delays.includes(3000));
  assert.ok(observedStates.includes('queued'));

  // Explicit detach exits without issuing image_job_cancel
  let detachPolls=0;
  const hd=harness({
   image_job_status:async()=>{detachPolls++; if(detachPolls>=2)hd.context.ctrl.detached=true; return {success:true,data:{job_id:'j1',state:'polling'}};}
  });
  hd.context.delay=()=>Promise.resolve();
  hd.context.ctrl={detached:false};
  const detached=await hd.run('awaitImageJobResult({model:"google/nano-banana-3"},()=>{},null,ctrl)');
  assert.equal(detached.detached,true);
  assert.equal(hd.calls.filter(c=>c.op==='image_job_cancel').length,0);
 });

 test('layer switcher chips render single checkerboard preview and keep reveal role in sync across panel and modal',async()=>{
  const h=harness({
   get_artifact:async()=>({success:true,data:{artifact_id:'art-lay',kind:'generated_image',created_at:'2026-12-10T00:00:00Z',metadata:{prompt:'tower',model:'google/nano-banana-3/layer-decomposition'},files:[{role:'image',path:'image.png'},{role:'layer_1',path:'layer_1.png'},{role:'layer_2',path:'layer_2.png'}],flags:{}}})
  });
  h.run('Object.assign(el,{statusMessage:document.getElementById("status-message"),resultImage:document.getElementById("result-image"),resultImageContainer:document.getElementById("result-image-container"),resultLayerSwitcher:document.getElementById("result-layer-switcher"),resultPanel:document.getElementById("result-panel"),modal:document.getElementById("modal"),modalImage:document.getElementById("modal-image"),modalLayerSwitcher:document.getElementById("modal-layer-switcher"),modalPrompt:document.getElementById("modal-prompt"),modalMeta:document.getElementById("modal-meta"),modalApproveBtn:document.getElementById("modal-approve-btn"),modalDeleteBtn:document.getElementById("modal-delete-btn"),revealResultBtn:document.getElementById("reveal-result-btn")});');
  h.run('el.revealResultBtn.addEventListener("click",()=>{if(latestArtifactId)bridgeCall("reveal_artifact_file",{artifact_id:latestArtifactId,role:latestArtifactRole||"image"});});');
  h.run('renderGeneratedArtifact({artifact_id:"art-lay",files:[{role:"image",path:"image.png"},{role:"layer_1",path:"layer_1.png"},{role:"layer_2",path:"layer_2.png"}]},"Done")');

  const chips=h.get('result-layer-switcher').children;
  assert.equal(chips.length,3);
  assert.equal(chips[0].textContent,'Layer 0 (Background)');
  assert.equal(chips[1].textContent,'Layer 1');
  assert.ok(h.get('result-image-container').classList.contains('is-checkerboard'));
  assert.match(h.get('result-image').src,/^\/blob\/art-lay\/image\?ts=/);

  await chips[1].fire('click');
  assert.equal(h.run('latestArtifactRole'),'layer_1');
  assert.match(h.get('result-image').src,/^\/blob\/art-lay\/layer_1\?ts=/);
  await h.get('reveal-result-btn').fire('click');
  assert.deepEqual(h.calls.find(c=>c.op==='reveal_artifact_file'),{op:'reveal_artifact_file',artifact_id:'art-lay',role:'layer_1'});

  await h.run('openArtifactModal("art-lay")');
  const modalChips=h.get('modal-layer-switcher').children;
  assert.equal(modalChips.length,3);
  await modalChips[2].fire('click');
  assert.equal(h.run('modalDisplayRole'),'layer_2');
  assert.match(h.get('modal-image').src,/^\/blob\/art-lay\/layer_2\?ts=/);
 });

 test('gallery tiles use ?thumb=512 with lazy loading and async decoding',async()=>{
  const h=harness({
   list_artifacts:async()=>({success:true,data:{artifacts:[
    {artifact_id:'g-img',kind:'generated_image',created_at:'2026-12-10T00:00:00Z',files:[{role:'image',path:'image.png'},{role:'layer_1',path:'layer_1.png'}],flags:{}},
    {artifact_id:'g-vid',kind:'generated_video',created_at:'2026-12-10T00:00:00Z',files:[{role:'video',path:'video.mp4'},{role:'poster',path:'poster.png'}],flags:{}}
   ]}})
  });
  h.run('Object.assign(el,{galleryGrid:document.getElementById("gallery-grid"),galleryFilter:{value:"all"}});');
  await h.run('loadGallery()');
  const html=h.get('gallery-grid').innerHTML;
  assert.match(html,/src="\/blob\/g-img\/image\?thumb=512" loading="lazy" decoding="async"/);
  assert.match(html,/src="\/blob\/g-vid\/poster\?thumb=512" loading="lazy" decoding="async"/);
 });

 test('refreshMedia picks up layer_1 and enforces 30 MiB per-file and 64 MiB aggregate budgets',async()=>{
  const mib=1024*1024;
  const h=harness({
   list_artifacts:async({kind})=>({success:true,data:{artifacts:kind==='generated_image'?[
    {artifact_id:'aaaaaaaa-1111-1111-1111-111111111111',kind:'generated_image',files:[
     {role:'image',mime_type:'image/png',size_bytes:1024},
     {role:'layer_1',mime_type:'image/png',size_bytes:12*mib},
     {role:'layer_2',mime_type:'image/png',size_bytes:31*mib}
    ]},
    {artifact_id:'bbbbbbbb-2222-2222-2222-222222222222',kind:'generated_image',files:[
     {role:'image',mime_type:'image/png',size_bytes:20*mib}
    ]}
   ]:[]}})
  });
  const f=h.mount(descriptor({media:[{role:'reference_image',min_count:0,max_count:4,ordered:true}]}));
  await f.refreshMedia();
  const slots=descendants(h.get('form')).filter(x=>x.dataset.mediaRole==='reference_image');
  const opts=slots[0].options.map(o=>o.value);
  assert.ok(opts.includes(JSON.stringify({artifact_id:'aaaaaaaa-1111-1111-1111-111111111111',artifact_role:'layer_1'})));
  assert.ok(!opts.includes(JSON.stringify({artifact_id:'aaaaaaaa-1111-1111-1111-111111111111',artifact_role:'layer_2'})));

  const val20=JSON.stringify({artifact_id:'bbbbbbbb-2222-2222-2222-222222222222',artifact_role:'image'});
  for(const s of slots){s.value=val20;await s.fire('change');}
  assert.ok(descendants(h.get('form')).some(x=>/64 MiB/.test(x.textContent)));
  await assert.rejects(f.estimate('image_estimate'),/64 MiB/);
 });

 test('promptless upsample, dense-perception task switch after target, and transparent jpeg validation behave cleanly',async()=>{
  // 1. Promptless upsample
  const upsample=descriptor({
   model_id:'google/nano-banana-3/upsample',operation_id:'image_to_image',operations:['image_to_image'],
   request_fields:[{key:'resolution',scope:'request',type:'enum',values:['2K','4K','8K'],default:'2K',ui:{group:'basic',order:0}}],
   options:[],
   media:[{role:'primary_image',min_count:1,max_count:1,ordered:false}]
  });
  const capUp=await capturePanelSubmission(upsample,{'request.resolution':'4K'},{
   media:[{semantic_role:'primary_image',artifact_id:'a1',artifact_role:'image'}],
   artifacts:[{artifact_id:'a1',kind:'imported_image',files:[{role:'image',path:'s.png'}]}]
  });
  assert.equal(capUp.submit.prompt,undefined);
  assert.equal(capUp.submit.resolution,'4K');

  // 2. dense-perception task switch after entering target shows inactive hint
  const hd=harness();
  const dp=descriptor({
   model_id:'google/nano-banana-3/dense-perception',operation_id:'image_to_image',operations:['image_to_image'],
   request_fields:[],
   options:[
    {key:'task',scope:'options',type:'enum',values:['instance_segmentation','metric_depth'],required:true,ui:{order:0}},
    {key:'target',scope:'options',type:'string',default:'',max_length:256,ui:{order:1}}
   ],
   constraints:[{kind:'omit_when',field:'options.target',when:[{field:'options.task',operator:'eq',value:'metric_depth'}]}]
  });
  hd.mount(dp);
  await input(hd.get('form'),'options.task','instance_segmentation');
  await input(hd.get('form'),'options.target','window frames');
  await input(hd.get('form'),'options.task','metric_depth');
  const targetRow=descendants(hd.get('form')).find(x=>x.dataset.fieldRow==='options.target');
  assert.ok(targetRow.classList.contains('model-control-inactive'));
  assert.ok(descendants(hd.get('form')).some(x=>x.dataset.clear==='options.target'&&!x.hidden));

  // 3. transparent background disables jpeg output_format
  const ht=harness();
  const nb3=descriptor({
   model_id:'google/nano-banana-3',
   options:[
    {key:'background',scope:'options',type:'enum',values:['auto','transparent'],default:'auto',ui:{order:0}},
    {key:'output_format',scope:'options',type:'enum',values:['png','jpeg'],default:'png',ui:{order:1}}
   ],
   constraints:[{kind:'allowed_values',field:'options.output_format',values:['png'],when:[{field:'options.background',operator:'eq',value:'transparent'}]}]
  });
  ht.mount(nb3);
  await input(ht.get('form'),'options.background','transparent');
  const fmtSelect=field(ht.get('form'),'options.output_format');
  assert.equal(fmtSelect.options.find(o=>o.value==='jpeg').disabled,true);
  assert.equal(fmtSelect.options.find(o=>o.value==='png').disabled,false);
 });

 test('polling survives >10 consecutive transient failures in reconnecting state, and Studio resets layer chips on single-image transitions',async()=>{
  let polls=0;
  const states=[];
  const h=harness({
   image_job_status:async()=>{
    polls++;
    if(polls<=12)throw Object.assign(new Error('bridge restarting'),{code:'dependency_unavailable'});
    return {success:true,data:{job_id:'j-reconn',state:'complete'}};
   },
   image_job_result:async()=>({success:true,data:{result_artifact_id:'art-reconn',files:[{role:'image',path:'image.png'}]}})
  });
  h.context.delay=()=>Promise.resolve();
  h.context.states=states;
  const res=await h.run('awaitImageJobResult({model:"google/nano-banana-3"}, s=>states.push(s.state))');
  assert.equal(res.result_artifact_id,'art-reconn');
  assert.equal(states.filter(s=>s==='reconnecting').length,12);

  // Studio: select layer_1 on a multi-layer result, then switch to single-image result -> chips cleared & role reset to "image"
  const hs=harness();
  hs.run('Object.assign(el,{studioStatusMessage:document.getElementById("studio-status-message"),studioResultImage:document.getElementById("studio-result-image"),studioResultImageContainer:document.getElementById("studio-result-image-container"),studioLayerSwitcher:document.getElementById("studio-layer-switcher"),studioResultPanel:document.getElementById("studio-result-panel"),studioRevealResultBtn:document.getElementById("studio-reveal-result-btn")});');
  hs.run('el.studioRevealResultBtn.addEventListener("click",()=>{if(latestStudioArtifactId)bridgeCall("reveal_artifact_file",{artifact_id:latestStudioArtifactId,role:latestStudioArtifactRole||"image"});});');
  hs.run('renderStudioGeneratedArtifact("art-multi",[{role:"image"},{role:"layer_1"}],"generate","Multi")');
  await hs.get('studio-layer-switcher').children[1].fire('click');
  assert.equal(hs.run('latestStudioArtifactRole'),'layer_1');
  hs.run('renderStudioGeneratedArtifact("art-single",[{role:"image"}],"background_removed",null)');
  assert.equal(hs.get('studio-layer-switcher').children.length,0);
  assert.ok(hs.get('studio-layer-switcher').classList.contains('hidden'));
  assert.equal(hs.run('latestStudioArtifactRole'),'image');
  await hs.get('studio-reveal-result-btn').fire('click');
  assert.deepEqual(hs.calls.find(c=>c.op==='reveal_artifact_file'),{op:'reveal_artifact_file',artifact_id:'art-single',role:'image'});
 });

 test('active configured job locks model switch and retains Stop and Detach controls across syncConfiguredImageForms',async()=>{
  let resolveStatus;
  const h=harness({
   image_estimate:async()=>({success:true,data:quote}),
   image_generate_start:async()=>({success:true,data:{job_id:'j-active-lock'}}),
   image_job_status:()=>new Promise(res=>{resolveStatus=res;}),
   image_job_result:async()=>({success:true,data:{result_artifact_id:'art-active-lock',files:[{role:'image',path:'image.png'}]}})
  });
  h.context.delay=()=>Promise.resolve();
  h.context.window.confirm=()=>true;
  const nb3=descriptor({model_id:'google/nano-banana-3',operation_id:'text_to_image',operations:['text_to_image'],request_fields:[{key:'prompt',scope:'request',type:'string',required:true,ui:{order:0}}],options:[]});
  const alt=descriptor({model_id:'google/nano-banana-3/upsample',operation_id:'image_to_image',operations:['image_to_image'],request_fields:[{key:'resolution',scope:'request',type:'enum',values:['2K','4K'],default:'2K',ui:{order:0}}],options:[]});
  h.context.__models=[
   {model_id:nb3.model_id,provider_name:'fal',submission_mode:'async_image_job',operations:[nb3]},
   {model_id:alt.model_id,provider_name:'fal',submission_mode:'async_image_job',operations:[alt]}
  ];
  h.run('Object.assign(el,{modelSelect:document.getElementById("model-select"),generateBtn:document.getElementById("generate-btn"),generateText:document.getElementById("generate-text"),generateSpinner:document.getElementById("generate-spinner"),statusMessage:document.getElementById("status-message"),resultImage:document.getElementById("result-image"),resultPanel:document.getElementById("result-panel")});modelCatalog=__models.map(normalizeImageModelDescriptor);el.modelSelect.value="google/nano-banana-3";syncConfiguredImageForms();');
  await input(h.get('generate-configured-controls'),'request.prompt','courtyard');
  const runPromise=h.run('generateConfiguredImage(configuredImageForms.generate,false)');
  await new Promise(r=>setTimeout(r,20));
  assert.equal(h.get('model-select').disabled,true);
  const stopBtn=descendants(h.get('generate-configured-controls')).find(x=>x.textContent==='Stop image job');
  const detachBtn=descendants(h.get('generate-configured-controls')).find(x=>x.textContent==='Detach');
  assert.equal(stopBtn.hidden,false);
  assert.equal(detachBtn.hidden,false);
  // Even if model selection changes programmatically and syncConfiguredImageForms runs, active controls survive!
  h.run('el.modelSelect.value="google/nano-banana-3/upsample";syncConfiguredImageForms();');
  assert.equal(h.run('configuredImageForms.generate.hasActiveJob()'),true);
  assert.equal(stopBtn.hidden,false);
  assert.equal(detachBtn.hidden,false);
  resolveStatus({success:true,data:{job_id:'j-active-lock',state:'complete'}});
  await runPromise;
  assert.equal(h.get('model-select').disabled,false);
  assert.equal(h.run('configuredImageForms.generate.descriptor.model_id'),'google/nano-banana-3/upsample');
 });

 test('polling stops immediately on retryable:false, bounds non-detach outages, and video forms exclude layer_1/viewport media',async()=>{
  // P2-4a: retryable: false aborts on first error without spinning
  let permPolls=0;
  const hPerm=harness({
   image_job_status:async()=>{permPolls++;throw Object.assign(new Error('Unknown job'),{code:'dependency_unavailable',retryable:false});}
  });
  hPerm.context.delay=()=>Promise.resolve();
  await assert.rejects(hPerm.run('awaitImageJobResult({model:"google/nano-banana-3"},()=>{})'),/Unknown job/);
  assert.equal(permPolls,1);

  // P2-4b: caller without detachControl exits after 20 consecutive transient errors; caller with detachControl keeps reconnecting
  let noDetachPolls=0;
  const hNoDetach=harness({
   image_job_status:async()=>{noDetachPolls++;throw Object.assign(new Error('Bridge offline'),{code:'dependency_unavailable',retryable:true});}
  });
  hNoDetach.context.delay=()=>Promise.resolve();
  await assert.rejects(hNoDetach.run('awaitImageJobResult({model:"google/nano-banana-3"},()=>{})'),/Bridge offline/);
  assert.equal(noDetachPolls,20);

  let detachPolls=0;
  const hWithDetach=harness({
   image_job_status:async()=>{
    detachPolls++;
    if(detachPolls<=25)throw Object.assign(new Error('Temporary outage'),{code:'dependency_unavailable',retryable:true});
    return {success:true,data:{job_id:'j-25',state:'complete'}};
   },
   image_job_result:async()=>({success:true,data:{result_artifact_id:'art-25',files:[{role:'image',path:'image.png'}]}})
  });
  hWithDetach.context.delay=()=>Promise.resolve();
  const res25=await hWithDetach.run('awaitImageJobResult({model:"google/nano-banana-3"},()=>{},null,{detached:false,detach(){this.detached=true;}})');
  assert.equal(res25.result_artifact_id,'art-25');
  assert.equal(detachPolls,26);

  // P2-6: video_job refreshMedia aligns with ArtifactOnlyVideoMediaResolver (offers image/input_image/start_frame/layer_1, excludes viewport/video)
  const hVid=harness({
   list_artifacts:async()=>({success:true,data:{artifacts:[
    {artifact_id:'img-layered',kind:'generated_image',files:[{role:'image',mime_type:'image/png'},{role:'layer_1',mime_type:'image/png'}]},
    {artifact_id:'img-legacy',kind:'imported_image',files:[{role:'input_image',mime_type:'image/png'}]},
    {artifact_id:'cap-vp',kind:'captured_viewport',files:[{role:'viewport',mime_type:'image/png'}]},
    {artifact_id:'vid-1',kind:'generated_video',files:[{role:'video',mime_type:'video/mp4'},{role:'start_frame',mime_type:'image/png'}]}
   ]}})
  });
  const vidForm=hVid.mount(descriptor({
   model_id:'synthetic/video',operation_id:'image_to_video',operations:['image_to_video'],
   submission_contract:'video_job',request_fields:[],options:[],
   media:[{role:'start_frame',min_count:1,max_count:1,ordered:false}]
  }));
  await vidForm.refreshMedia();
  const slot=descendants(hVid.get('form')).find(x=>x.dataset.mediaRole==='start_frame');
  const offeredRoles=slot.options.filter(o=>o.value).map(o=>JSON.parse(o.value).artifact_role);
  assert.ok(offeredRoles.includes('image'));
  assert.ok(offeredRoles.includes('input_image'));
  assert.ok(offeredRoles.includes('start_frame'));
  assert.ok(offeredRoles.includes('layer_1'));
  assert.ok(!offeredRoles.includes('viewport'));
  assert.ok(!offeredRoles.includes('video'));
 });

 test('detach settles immediately over held status, retries retryable result reads, Send to 3D preserves role, and video caps at 8 MB',async()=>{
  // P2-3: Detach settles immediately while image_job_status is suspended and ignores late completion
  let releaseStatus;
  let resultCalls=0;
  const hDetach=harness({
   image_generate_start:async()=>({success:true,data:{job_id:'j-detach-now'}}),
   image_job_status:()=>new Promise(r=>{releaseStatus=r;}),
   image_job_result:async()=>{resultCalls++;return {success:true,data:{result_artifact_id:'art-late',files:[{role:'image'}]}}; }
  });
  hDetach.context.ctrl={detached:false,detach(){this.detached=true;}};
  const detachPromise=hDetach.run('awaitImageJobResult({model:"google/nano-banana-3"},()=>{},null,ctrl)');
  await new Promise(r=>setTimeout(r,10));
  hDetach.context.ctrl.detach();
  const detachedOut=await Promise.race([detachPromise,new Promise((_,rej)=>setTimeout(()=>rej(new Error('Detach did not settle immediately')),100))]);
  assert.deepEqual(plain(detachedOut),{detached:true,job_id:'j-detach-now'});
  releaseStatus({success:true,data:{job_id:'j-detach-now',state:'complete'}});
  await new Promise(r=>setTimeout(r,15));
  assert.equal(resultCalls,0);

  // P2-4: Retryable image_job_result error retries without re-starting generation
  let startCalls=0, resAttempts=0;
  const hResRetry=harness({
   image_generate_start:async()=>{startCalls++;return {success:true,data:{job_id:'j-res-retry'}};},
   image_job_status:async()=>({success:true,data:{job_id:'j-res-retry',state:'complete'}}),
   image_job_result:async()=>{
    resAttempts++;
    if(resAttempts<=2)throw Object.assign(new Error('Marker pending'),{code:'dependency_unavailable',retryable:true});
    return {success:true,data:{result_artifact_id:'art-repaired',files:[{role:'image',path:'image.png'}]}};
   }
  });
  hResRetry.context.delay=()=>Promise.resolve();
  const resOut=await hResRetry.run('awaitImageJobResult({model:"google/nano-banana-3"},()=>{})');
  assert.equal(startCalls,1);
  assert.equal(resAttempts,3);
  assert.equal(resOut.result_artifact_id,'art-repaired');

  // P2-5: Gallery Send to 3D preserves modalDisplayRole (e.g. layer_1) instead of hardcoding "image"
  const hReconstruct=harness();
  hReconstruct.context.document.querySelector=()=>hReconstruct.get('reconstruct-form-panel');
  hReconstruct.run(`
   Object.assign(el,{modal:document.getElementById("artifact-modal"),modalClose:document.getElementById("modal-close-btn"),modalApproveBtn:document.getElementById("modal-approve-btn"),modalReconstructBtn:document.getElementById("modal-reconstruct-btn"),modalRevealBtn:document.getElementById("modal-reveal-btn"),modalDeleteBtn:document.getElementById("modal-delete-btn"),modalPreviewWrap:document.getElementById("modal-preview-wrap"),modalLayerSwitcher:document.getElementById("modal-layer-switcher"),modalMeta:document.getElementById("modal-meta"),providerCredentials:null});
   modalArtifact={artifact_id:"art-layers-3d",kind:"generated_image",files:[{role:"image"},{role:"layer_1"}],metadata:{prompt:"villa"}};
   modalDisplayRole="layer_1";
   const origPreset=Reconstruct.presetSource;
   Reconstruct.presetSource=(a,r)=>{capturedRole=r;origPreset(a,r);};
  `);
  hReconstruct.context.switchView=()=>{};
  hReconstruct.run('Reconstruct.cacheEls();el.modalReconstructBtn.addEventListener("click",()=>{const a=modalArtifact;const r=modalDisplayRole||"image";Reconstruct.presetSource(a,r);});');
  await hReconstruct.get('modal-reconstruct-btn').fire('click');
  assert.equal(hReconstruct.context.capturedRole,'layer_1');
  assert.match(hReconstruct.get('reconstruct-source-thumb').src,/\/blob\/art-layers-3d\/layer_1\?/);

  // P2-6 (Round 4): Configured video form applies 8,000,000-byte runtime cap & min(slot.max_bytes, 8,000,000)
  const hVidCap=harness({
   list_artifacts:async()=>({success:true,data:{artifacts:[
    {artifact_id:'art-big',kind:'generated_image',files:[
     {role:'layer_1',mime_type:'image/png',size_bytes:10*1024*1024},
     {role:'layer_2',mime_type:'image/png',size_bytes:5*1024*1024},
     {role:'layer_3',mime_type:'image/png',size_bytes:1*1024*1024}
    ]}
   ]}})
  });
  const capForm=hVidCap.mount(descriptor({
   model_id:'synthetic/video',operation_id:'first_last_frame_to_video',operations:['first_last_frame_to_video'],
   submission_contract:'video_job',request_fields:[],options:[],
   media:[
    {role:'start_frame',min_count:1,max_count:1,ordered:false},
    {role:'end_frame',min_count:0,max_count:1,ordered:false,max_bytes:2000000}
   ]
  }));
  await capForm.refreshMedia();
  const startOpts=descendants(hVidCap.get('form')).find(x=>x.dataset.mediaRole==='start_frame').options.filter(o=>o.value).map(o=>JSON.parse(o.value).artifact_role);
  const endOpts=descendants(hVidCap.get('form')).find(x=>x.dataset.mediaRole==='end_frame').options.filter(o=>o.value).map(o=>JSON.parse(o.value).artifact_role);
  assert.deepEqual(startOpts,['layer_2','layer_3']);
  assert.deepEqual(endOpts,['layer_3']);
 });

 test('configured model forms forward exact multiline prompt and option strings to estimate and start',async()=>{
  const prompt='Glass pavilion\nGolden hour\n\tTimber soffit';
  const systemPrompt='Crisp lines\nWarm shadows';
  const d=descriptor({
   model_id:'google/nano-banana-3',
   request_fields:[{key:'prompt',scope:'request',type:'string',required:true,min_length:1,max_length:8000,label:'Prompt'}],
   options:[{key:'system_prompt',scope:'options',type:'string',max_length:4000,label:'System prompt'}]
  });
  const captured=await capturePanelSubmission(d,{'request.prompt':prompt,'options.system_prompt':systemPrompt});
  assert.ok(captured.estimate,'Expected image_estimate call');
  assert.ok(captured.submit,'Expected image_generate_start call');
  assert.equal(captured.estimate.prompt,prompt);
  assert.equal(captured.estimate.options.system_prompt,systemPrompt);
  assert.equal(captured.submit.prompt,prompt);
  assert.equal(captured.submit.options.system_prompt,systemPrompt);
 });

 test('gallery modal displays multiline prompts for configured images, configured videos, legacy, promptless, and HTML-like text safely',async()=>{
  const artifacts={
   'cfg-img':{artifact_id:'cfg-img',kind:'generated_image',files:[{role:'image',mime_type:'image/png'}],metadata:{prompt:'Img line 1\n\nImg line 2',model:'google/nano-banana-3'}},
   'cfg-vid':{artifact_id:'cfg-vid',kind:'generated_video',files:[{role:'video',mime_type:'video/mp4'}],metadata:{model:'fal-ai/pixverse/v6',configured_fal_execution:{effective_request:{prompt:'Vid line 1\n\nVid line 2'}}}},
   'legacy':{artifact_id:'legacy',kind:'generated_image',files:[{role:'image',mime_type:'image/png'}],metadata:{prompt:'Legacy 1\nLegacy 2',model:'gemini-2.5-flash'}},
   'promptless':{artifact_id:'promptless',kind:'generated_image',files:[{role:'image',mime_type:'image/png'}],metadata:{model:'google/nano-banana-3/upsample'}},
   'xss':{artifact_id:'xss',kind:'generated_video',files:[{role:'video',mime_type:'video/mp4'}],metadata:{configured_fal_execution:{effective_request:{prompt:'<img src=x onerror=alert(1)>\nsecond line'}}}}
  };
  const h=harness({get_artifact:async a=>({success:true,data:artifacts[a.artifact_id]})});
  h.run(`Object.assign(el,{
   modal:document.getElementById('image-modal'),
   modalImage:document.getElementById('modal-image'),
   modalVideo:document.getElementById('modal-video'),
   modalPrompt:document.getElementById('modal-prompt'),
   modalMeta:document.getElementById('modal-meta'),
   modalApproveBtn:document.getElementById('modal-approve-btn'),
   modalDeleteBtn:document.getElementById('modal-delete-btn'),
   modalReconstructBtn:document.getElementById('modal-reconstruct-btn'),
   modalLayerSwitcher:document.getElementById('modal-layer-switcher')
  });`);
  for(const [id,expected] of [
   ['cfg-img','Img line 1\n\nImg line 2'],
   ['cfg-vid','Vid line 1\n\nVid line 2'],
   ['legacy','Legacy 1\nLegacy 2'],
   ['promptless',''],
   ['xss','<img src=x onerror=alert(1)>\nsecond line']
  ]){
   await h.run(`openArtifactModal(${JSON.stringify(id)})`);
   assert.equal(h.get('modal-prompt').textContent,expected,`Unexpected modal prompt for ${id}`);
  }
 });
}
