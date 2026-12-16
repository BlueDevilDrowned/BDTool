"use strict";Object.defineProperties(exports,{__esModule:{value:!0},[Symbol.toStringTag]:{value:"Module"}});const e=require("solid-js/web"),d=require("solid-js"),Q=require("solid-js/store"),E=require("@opencode/plugin/gui"),X=require("@opencode/plugin/rpc"),N={type:"object",properties:{directory:{type:"string"}},additionalProperties:!1},D={type:"object",properties:{isUnityProject:{type:"boolean"},directory:{type:"string"},bdtoolAvailable:{type:"boolean"},editorConnected:{type:"boolean"},editorVersion:{type:["string","null"]},editorProvider:{type:"string"},consoleErrors:{type:["integer","null"]},consoleWarnings:{type:["integer","null"]},busyAction:{type:["string","null"],enum:["refresh","diagnose","tests","gate",null]},lastDiagnose:{type:["object","null"]},lastTests:{type:["object","null"]},lastGate:{type:["object","null"]},lastError:{type:["string","null"]},updatedAt:{type:"string"}},required:["isUnityProject","directory","bdtoolAvailable","editorConnected","editorVersion","editorProvider","busyAction","lastDiagnose","lastTests","lastGate","lastError","updatedAt"],additionalProperties:!0},Y=X.Rpc.define({id:"bdtool-unity",methods:{getState:{input:N,output:D},refreshEditor:{input:N,output:D},runDiagnose:{input:{type:"object",properties:{directory:{type:"string"},mode:{type:"string",enum:["auto","dotnet","editor-log"]},maxDiagnostics:{type:"integer",minimum:1,maximum:500}},additionalProperties:!1},output:D},runTests:{input:{type:"object",properties:{directory:{type:"string"},testMode:{type:"string",enum:["EditMode","PlayMode"]},filter:{type:"string"}},additionalProperties:!1},output:D},runGate:{input:{type:"object",properties:{directory:{type:"string"},targetFiles:{type:"array",items:{type:"string"}}},additionalProperties:!1},output:D}},events:{statusChanged:{schema:{type:"object",properties:{directory:{type:"string"},state:D},required:["directory","state"],additionalProperties:!0}}}});var ee=e.template("<div class=bdu-tabs role=tablist><button type=button class=bdu-tab role=tab><span>编译 &amp; Console</span></button><button type=button class=bdu-tab role=tab><span>测试</span></button><button type=button class=bdu-tab role=tab><span>门禁校验 (Gate)"),te=e.template("<div class=bdu-toolbar><div class=bdu-segmented role=group aria-label=诊断模式>"),re=e.template("<div class=bdu-toolbar><div class=bdu-segmented role=group aria-label=测试模式></div><input type=text class=bdu-input placeholder=可选过滤词（如测试类名）>"),ne=e.template("<div class=bdu-toolbar>"),ae=e.template("<div class=bdu-body>"),se=e.template("<div class=bdu-panel><div class=bdu-header><div class=bdu-header-info><div class=bdu-title-row><span class=bdu-dot></span><span>BDTool Unity</span></div><div class=bdu-subtitle>"),W=e.template("<span class=bdu-badge>"),oe=e.template("<div class=bdu-empty>打开包含 <code>Assets/</code> 与 <code>ProjectSettings/</code> 的 Unity 项目后， 将自动启用 BDTool MCP、Unity Skills 与工程诊断面板。"),O=e.template("<span class=bdu-tab-count>"),ie=e.template("<span class=bdu-tab-count>/"),le=e.template("<div class=bdu-summary data-tone=danger>"),J=e.template("<button type=button class=bdu-seg-btn>"),de=e.template("<div class=bdu-empty>点击“运行诊断”检查 Unity C# 编译错误（支持 Editor 离线时的 dotnet 诊断）。"),ce=e.template("<div class=bdu-badges><span class=bdu-badge>Assets 错误: </span><span class=bdu-badge>Packages 错误: </span><span class=bdu-badge>警告: </span><span class=bdu-badge>临时注入脚本数: </span><span class=bdu-badge>模式: "),q=e.template("<div class=bdu-summary>"),L=e.template("<div class=bdu-list>"),ue=e.template("<div class=bdu-empty>当前没有编译错误或警告条目。"),pe=e.template("<div class=bdu-card><div class=bdu-card-head><div class=bdu-card-meta><span class=bdu-badge></span></div></div><div class=bdu-loc></div><div class=bdu-msg>"),be=e.template("<div class=bdu-empty>选择 EditMode 或 PlayMode 并点击“运行测试”（需要 Unity Editor 在线）。"),ge=e.template("<span class=bdu-badge>耗时: <!>s"),fe=e.template("<div class=bdu-badges><span class=bdu-badge data-tone=success>通过: </span><span class=bdu-badge>失败: </span><span class=bdu-badge>跳过: </span><span class=bdu-badge>总计: "),me=e.template("<div class=bdu-loc>"),K=e.template("<div class=bdu-msg>"),he=e.template("<pre class=bdu-trace>"),ye=e.template("<div class=bdu-card><div class=bdu-card-head><span class=bdu-code>"),ve=e.template("<div class=bdu-empty>运行 <code>workflow.verify-code-change</code> 门禁校验（Unity 离线时自动回退至离线 dotnet 编译校验）。"),$e=e.template("<span class=bdu-badge data-tone=warning>离线 dotnet 回退"),we=e.template("<div class=bdu-badges><span class=bdu-badge>"),Ce=e.template("<span class=bdu-badge data-tone=danger>失败阶段: "),xe=e.template("<div class=bdu-step><div><div class=bdu-code></div></div><span class=bdu-badge>"),_e=e.template("<div class=bdu-card><div class=bdu-loc></div><div class=bdu-msg>");const Se=`
.bdu-panel {
  display: flex;
  flex-direction: column;
  height: 100%;
  min-height: 0;
  color: var(--text-base, #e5e7eb);
  background: var(--background-base, transparent);
  font-size: 12.5px;
  line-height: 1.45;
}
.bdu-header {
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 8px;
  padding: 10px 12px;
  border-bottom: 1px solid var(--border-weak-base, rgba(128, 128, 128, 0.2));
}
.bdu-header-info {
  display: flex;
  flex-direction: column;
  gap: 2px;
  min-width: 0;
}
.bdu-title-row {
  display: flex;
  align-items: center;
  gap: 6px;
  font-weight: 600;
  color: var(--text-strong, inherit);
}
.bdu-subtitle {
  font-size: 11px;
  color: var(--text-weak, rgba(156, 163, 175, 0.9));
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
}
.bdu-dot {
  width: 7px;
  height: 7px;
  border-radius: 999px;
  flex-shrink: 0;
  background: var(--text-weak, #9ca3af);
}
.bdu-dot[data-state="online"] {
  background: var(--icon-success-base, #22c55e);
}
.bdu-dot[data-state="offline"] {
  background: var(--icon-warning-base, #f59e0b);
}
.bdu-dot[data-state="error"] {
  background: var(--icon-critical-base, #ef4444);
}
.bdu-tabs {
  display: flex;
  gap: 4px;
  padding: 8px 12px 0;
  border-bottom: 1px solid var(--border-weak-base, rgba(128, 128, 128, 0.2));
}
.bdu-tab {
  appearance: none;
  border: none;
  border-bottom: 2px solid transparent;
  background: transparent;
  color: var(--text-weak, #9ca3af);
  padding: 6px 10px 8px;
  font-size: 12px;
  font-weight: 500;
  cursor: pointer;
  display: inline-flex;
  align-items: center;
  gap: 5px;
}
.bdu-tab:hover {
  color: var(--text-base, #e5e7eb);
}
.bdu-tab[data-active="true"] {
  color: var(--text-strong, #ffffff);
  border-bottom-color: var(--border-interactive-base, #3b82f6);
}
.bdu-tab-count {
  font-size: 10.5px;
  padding: 0 5px;
  border-radius: 999px;
  background: var(--surface-raised-base, rgba(128, 128, 128, 0.18));
}
.bdu-tab-count[data-tone="danger"] {
  background: rgba(239, 68, 68, 0.18);
  color: var(--text-critical-base, #f87171);
}
.bdu-tab-count[data-tone="success"] {
  background: rgba(34, 197, 94, 0.16);
  color: var(--text-success-base, #4ade80);
}
.bdu-body {
  flex: 1;
  min-height: 0;
  overflow-y: auto;
  padding: 12px;
  display: flex;
  flex-direction: column;
  gap: 10px;
}
.bdu-toolbar {
  display: flex;
  flex-wrap: wrap;
  align-items: center;
  gap: 6px;
}
.bdu-segmented {
  display: inline-flex;
  border: 1px solid var(--border-weak-base, rgba(128, 128, 128, 0.25));
  border-radius: 6px;
  overflow: hidden;
}
.bdu-seg-btn {
  appearance: none;
  border: none;
  background: transparent;
  color: var(--text-weak, #9ca3af);
  padding: 4px 8px;
  font-size: 11.5px;
  cursor: pointer;
}
.bdu-seg-btn[data-active="true"] {
  background: var(--surface-raised-base, rgba(128, 128, 128, 0.22));
  color: var(--text-strong, #ffffff);
  font-weight: 500;
}
.bdu-input {
  flex: 1;
  min-width: 120px;
  height: 28px;
  padding: 0 8px;
  border-radius: 6px;
  border: 1px solid var(--border-weak-base, rgba(128, 128, 128, 0.28));
  background: var(--surface-base, rgba(128, 128, 128, 0.08));
  color: var(--text-base, inherit);
  font-size: 12px;
  outline: none;
}
.bdu-input:focus {
  border-color: var(--border-interactive-base, #3b82f6);
}
.bdu-badges {
  display: flex;
  flex-wrap: wrap;
  gap: 6px;
}
.bdu-badge {
  display: inline-flex;
  align-items: center;
  gap: 4px;
  padding: 2px 8px;
  border-radius: 999px;
  font-size: 11px;
  font-weight: 500;
  border: 1px solid var(--border-weak-base, rgba(128, 128, 128, 0.22));
  background: var(--surface-base, rgba(128, 128, 128, 0.1));
  color: var(--text-base, inherit);
}
.bdu-badge[data-tone="danger"] {
  border-color: rgba(239, 68, 68, 0.35);
  background: rgba(239, 68, 68, 0.14);
  color: var(--text-critical-base, #f87171);
}
.bdu-badge[data-tone="warning"] {
  border-color: rgba(245, 158, 11, 0.35);
  background: rgba(245, 158, 11, 0.14);
  color: var(--text-warning-base, #fbbf24);
}
.bdu-badge[data-tone="success"] {
  border-color: rgba(34, 197, 94, 0.35);
  background: rgba(34, 197, 94, 0.14);
  color: var(--text-success-base, #4ade80);
}
.bdu-summary {
  padding: 8px 10px;
  border-radius: 6px;
  border: 1px solid var(--border-weak-base, rgba(128, 128, 128, 0.22));
  background: var(--surface-base, rgba(128, 128, 128, 0.08));
  font-size: 12px;
  word-break: break-word;
}
.bdu-summary[data-tone="danger"] {
  border-color: rgba(239, 68, 68, 0.35);
  background: rgba(239, 68, 68, 0.09);
}
.bdu-summary[data-tone="success"] {
  border-color: rgba(34, 197, 94, 0.35);
  background: rgba(34, 197, 94, 0.09);
}
.bdu-list {
  display: flex;
  flex-direction: column;
  gap: 8px;
}
.bdu-card {
  display: flex;
  flex-direction: column;
  gap: 6px;
  padding: 9px 10px;
  border-radius: 7px;
  border: 1px solid var(--border-weak-base, rgba(128, 128, 128, 0.22));
  background: var(--surface-base, rgba(128, 128, 128, 0.06));
}
.bdu-card-head {
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 6px;
}
.bdu-card-meta {
  display: flex;
  align-items: center;
  gap: 6px;
  min-width: 0;
  flex-wrap: wrap;
}
.bdu-code {
  font-family: var(--font-family-mono, ui-monospace, SFMono-Regular, Menlo, monospace);
  font-size: 11px;
  font-weight: 600;
}
.bdu-loc {
  font-family: var(--font-family-mono, ui-monospace, SFMono-Regular, Menlo, monospace);
  font-size: 11px;
  color: var(--text-weak, #9ca3af);
  word-break: break-all;
}
.bdu-msg {
  font-size: 12px;
  color: var(--text-base, inherit);
  word-break: break-word;
}
.bdu-trace {
  margin: 0;
  padding: 6px 8px;
  border-radius: 5px;
  background: var(--background-weak, rgba(0, 0, 0, 0.2));
  font-family: var(--font-family-mono, ui-monospace, SFMono-Regular, Menlo, monospace);
  font-size: 11px;
  color: var(--text-weak, #9ca3af);
  white-space: pre-wrap;
  word-break: break-word;
  max-height: 150px;
  overflow-y: auto;
}
.bdu-step {
  display: flex;
  align-items: flex-start;
  justify-content: space-between;
  gap: 8px;
  padding: 6px 8px;
  border-radius: 6px;
  border: 1px solid var(--border-weak-base, rgba(128, 128, 128, 0.18));
}
.bdu-empty {
  padding: 20px 12px;
  text-align: center;
  color: var(--text-weak, #9ca3af);
  font-size: 12px;
}
`;function Z(t){return t.replace(/\\/g,"/")}function H(t,b){const v=t.trim();if(!v)return null;const C=Z(v),S=Z(b).replace(/\/+$/,"");return S&&C.toLowerCase().startsWith(`${S.toLowerCase()}/`)?C.slice(S.length+1):/^(Assets|Packages|ProjectSettings)\//i.test(C)||!/^[a-zA-Z]:\//.test(C)&&!C.startsWith("/")?C:null}function ke(t){if(!t)return"";const b=t.split(".");return b.length>=2?`${b[0]}.${b[1]}`:t}function V(t){return t.file?t.line>0?`${t.file}:${t.line}${t.column>0?`:${t.column}`:""}`:t.file:"(未知文件)"}function j(t){return t!==null&&typeof t=="object"&&"isUnityProject"in t&&"directory"in t}function Ae(t){const b=typeof t.directory=="string"?t.directory:"",v=t.state;return!b||!j(v)?null:{directory:b,state:v}}function Ue(t){if(t.busyAction==="diagnose")return{label:"Unity · 诊断中...",tone:"warning"};if(t.busyAction==="tests")return{label:"Unity · 测试中...",tone:"warning"};if(t.busyAction==="gate")return{label:"Unity · 门禁校验中...",tone:"warning"};if(t.busyAction==="refresh")return{label:"Unity · 刷新中...",tone:"warning"};const b=t.lastDiagnose?.errorCount??t.consoleErrors??0,v=t.lastDiagnose?.warningCount??t.consoleWarnings??0,C=ke(t.editorVersion);return b>0?{label:`Unity · ${b} 编译错误`,tone:"danger"}:t.editorConnected?{label:C?`Unity ${C} · 在线`:"Unity · 在线",tone:v>0?"warning":"success"}:{label:`Unity · 离线 · ${b} 错`,tone:"warning"}}function Pe(t){const{ctx:b}=t,[v,C]=d.createSignal("diagnose"),[S,U]=d.createSignal("auto"),[M,G]=d.createSignal("EditMode"),[z,I]=d.createSignal(""),f=d.createMemo(()=>t.getState(t.panelProps.session.directory)),P=d.createMemo(()=>!!f()?.busyAction),F=d.createMemo(()=>(f()?.lastDiagnose?.diagnostics??[]).filter(h=>h.severity.toLowerCase()==="error")),o=n=>{const h=t.panelProps.session,y=t.panelProps.screen,m=H(n.file,h.directory);m&&y.composer.attach({type:"file",path:m,...n.line>0?{selection:{startLine:n.line,endLine:n.line,startChar:Math.max(0,n.column-1),endChar:Math.max(0,n.column)}}:{}});const k=V(n),T=n.code?`[${n.code}] `:"";y.composer.insert(`请修复以下 Unity C# 编译错误，并在修复后通过 BDTool 验证编译通过：
- 位置: ${k}
- 错误: ${T}${n.message}
`),y.composer.focus(),b.toast.show({title:"已将错误发送到 AI 输入框",variant:"success"})},c=()=>{const n=F();if(n.length===0)return;const h=t.panelProps.session,y=t.panelProps.screen,m=new Set;for(const x of n){if(m.size>=5)break;const r=H(x.file,h.directory);r&&!m.has(r)&&(m.add(r),y.composer.attach({type:"file",path:r}))}const k=n.slice(0,20).map((x,r)=>{const i=x.code?`[${x.code}] `:"";return`${r+1}. ${V(x)} — ${i}${x.message}`}),T=n.length>20?`
（其余 ${n.length-20} 条错误已省略）`:"";y.composer.insert(`请分析并修复以下 ${n.length} 个 Unity 编译错误，完成后用 BDTool 编译诊断确认清零：
${k.join(`
`)}${T}
`),y.composer.focus(),b.toast.show({title:`已将 ${n.length} 条错误发送到 AI 输入框`,variant:"success"})},p=n=>{const h=t.panelProps.screen,y=n.stackTrace?`
堆栈:
\`\`\`
${n.stackTrace.slice(0,1200)}
\`\`\``:"";h.composer.insert(`请修复以下失败的 Unity 测试用例，并在修复后重新运行验证：
- 用例: ${n.fullName||n.name}
- 错误: ${n.message||"(无详细错误)"}${y}
`),h.composer.focus(),b.toast.show({title:"已将失败用例发送到 AI 输入框",variant:"success"})},u=()=>{const n=f()?.lastGate;if(!n)return;const h=t.panelProps.screen,y=["Unity 代码变更门禁校验未通过，请排查并修复：",`- 摘要: ${n.summary}`];n.failedStage&&y.push(`- 失败阶段: ${n.failedStage}`);for(const m of n.consoleErrors.slice(0,10)){const k=m.file?`${m.file}${m.line>0?`:${m.line}`:""} `:"",T=m.errorCode?`[${m.errorCode}] `:"";y.push(`- Console: ${k}${T}${m.message}`)}if(n.compileDiagnose&&n.compileDiagnose.diagnostics.length>0)for(const m of n.compileDiagnose.diagnostics.slice(0,10)){const k=m.code?`[${m.code}] `:"";y.push(`- Compile: ${V(m)} ${k}${m.message}`)}h.composer.insert(`${y.join(`
`)}
`),h.composer.focus(),b.toast.show({title:"已将门禁失败详情发送到 AI 输入框",variant:"success"})},w=d.createMemo(()=>{const n=f();return!n||!n.isUnityProject?"offline":(n.lastDiagnose?.errorCount??n.consoleErrors??0)>0?"error":n.editorConnected?"online":"offline"});return(()=>{var n=se(),h=n.firstChild,y=h.firstChild,m=y.firstChild,k=m.firstChild;k.nextSibling;var T=m.nextSibling;return e.insert(m,e.createComponent(d.Show,{get when(){return f()?.editorVersion},children:x=>(()=>{var r=W();return e.insert(r,x),r})()}),null),e.insert(T,e.createComponent(d.Show,{get when(){return f()?.isUnityProject},fallback:"当前目录不是 Unity 项目（未检测到 Assets/ 与 ProjectSettings/）",get children(){return[e.memo(()=>f()?.editorConnected?"Editor 已连接":"Editor 离线")," · ","Provider: ",e.memo(()=>f()?.editorProvider??"auto"),e.memo(()=>f()?.bdtoolAvailable?"":" · 未找到 bdtool.dll")]}})),e.insert(h,e.createComponent(b.ui.IconButton,{icon:"refresh",label:"刷新 Unity Editor 连接",get busy(){return f()?.busyAction==="refresh"},get disabled(){return!f()?.isUnityProject||P()},onClick:()=>{t.onRefresh(t.panelProps.session)}}),null),e.insert(n,e.createComponent(d.Show,{get when(){return f()?.isUnityProject},get fallback(){return oe()},get children(){return[(()=>{var x=ee(),r=x.firstChild;r.firstChild;var i=r.nextSibling;i.firstChild;var a=i.nextSibling;return a.firstChild,r.$$click=()=>C("diagnose"),e.insert(r,e.createComponent(d.Show,{get when(){return f()?.lastDiagnose},children:s=>(()=>{var l=O();return e.insert(l,()=>s().errorCount),e.effect(()=>e.setAttribute(l,"data-tone",s().errorCount>0?"danger":"success")),l})()}),null),i.$$click=()=>C("tests"),e.insert(i,e.createComponent(d.Show,{get when(){return f()?.lastTests},children:s=>(()=>{var l=ie(),$=l.firstChild;return e.insert(l,()=>s().passed,$),e.insert(l,()=>s().total,null),e.effect(()=>e.setAttribute(l,"data-tone",s().failed>0?"danger":s().allPassed?"success":void 0)),l})()}),null),a.$$click=()=>C("gate"),e.insert(a,e.createComponent(d.Show,{get when(){return f()?.lastGate},children:s=>(()=>{var l=O();return e.insert(l,()=>s().passed?"PASS":"FAIL"),e.effect(()=>e.setAttribute(l,"data-tone",s().passed?"success":"danger")),l})()}),null),e.effect(s=>{var l=v()==="diagnose",$=v()==="tests",g=v()==="gate";return l!==s.e&&e.setAttribute(r,"data-active",s.e=l),$!==s.t&&e.setAttribute(i,"data-active",s.t=$),g!==s.a&&e.setAttribute(a,"data-active",s.a=g),s},{e:void 0,t:void 0,a:void 0}),x})(),(()=>{var x=ae();return e.insert(x,e.createComponent(d.Show,{get when(){return f()?.lastError},children:r=>(()=>{var i=le();return e.insert(i,r),i})()}),null),e.insert(x,e.createComponent(d.Show,{get when(){return v()==="diagnose"},get children(){return[(()=>{var r=te(),i=r.firstChild;return e.insert(i,e.createComponent(d.For,{each:["auto","dotnet","editor-log"],children:a=>(()=>{var s=J();return s.$$click=()=>U(a),e.insert(s,a),e.effect(()=>e.setAttribute(s,"data-active",S()===a)),s})()})),e.insert(r,e.createComponent(b.ui.Button,{variant:"contrast",size:"small",icon:"console",get busy(){return f()?.busyAction==="diagnose"},get disabled(){return P()},onClick:()=>{t.onDiagnose(t.panelProps.session,S())},children:"运行诊断"}),null),e.insert(r,e.createComponent(d.Show,{get when(){return F().length>0},get children(){return e.createComponent(b.ui.Button,{variant:"neutral",size:"small",icon:"prompt",onClick:c,get children(){return["全部错误发给 AI (",e.memo(()=>F().length),")"]}})}}),null),r})(),e.createComponent(d.Show,{get when(){return f()?.lastDiagnose},get fallback(){return de()},children:r=>[(()=>{var i=ce(),a=i.firstChild;a.firstChild;var s=a.nextSibling;s.firstChild;var l=s.nextSibling;l.firstChild;var $=l.nextSibling;$.firstChild;var g=$.nextSibling;return g.firstChild,e.insert(a,()=>r().assetsErrorCount,null),e.insert(s,()=>r().packagesErrorCount,null),e.insert(l,()=>r().warningCount,null),e.insert($,()=>r().untrackedAssetScripts.length,null),e.insert(g,()=>r().modeUsed,null),e.effect(_=>{var A=r().assetsErrorCount>0?"danger":"success",R=r().packagesErrorCount>0?"warning":void 0,B=r().warningCount>0?"warning":void 0;return A!==_.e&&e.setAttribute(a,"data-tone",_.e=A),R!==_.t&&e.setAttribute(s,"data-tone",_.t=R),B!==_.a&&e.setAttribute(l,"data-tone",_.a=B),_},{e:void 0,t:void 0,a:void 0}),i})(),(()=>{var i=q();return e.insert(i,()=>r().summary),e.effect(()=>e.setAttribute(i,"data-tone",r().hasErrors?"danger":"success")),i})(),e.createComponent(d.Show,{get when(){return r().diagnostics.length>0},get fallback(){return ue()},get children(){var i=L();return e.insert(i,e.createComponent(d.For,{get each(){return r().diagnostics},children:a=>{const s=a.severity.toLowerCase()==="error";return(()=>{var l=pe(),$=l.firstChild,g=$.firstChild,_=g.firstChild,A=$.nextSibling,R=A.nextSibling;return e.setAttribute(_,"data-tone",s?"danger":"warning"),e.insert(_,()=>a.code||a.severity),e.insert(g,e.createComponent(d.Show,{get when(){return a.category},get children(){var B=W();return e.insert(B,()=>a.category),B}}),null),e.insert($,e.createComponent(b.ui.Button,{variant:"ghost",size:"small",icon:"prompt",onClick:()=>o(a),children:"发给 AI 修复"}),null),e.insert(A,()=>V(a)),e.insert(R,()=>a.message),l})()}})),i}})]})]}}),null),e.insert(x,e.createComponent(d.Show,{get when(){return v()==="tests"},get children(){return[(()=>{var r=re(),i=r.firstChild,a=i.nextSibling;return e.insert(i,e.createComponent(d.For,{each:["EditMode","PlayMode"],children:s=>(()=>{var l=J();return l.$$click=()=>G(s),e.insert(l,s),e.effect(()=>e.setAttribute(l,"data-active",M()===s)),l})()})),a.$$input=s=>I(s.currentTarget.value),e.insert(r,e.createComponent(b.ui.Button,{variant:"contrast",size:"small",icon:"flask",get busy(){return f()?.busyAction==="tests"},get disabled(){return P()},onClick:()=>{t.onRunTests(t.panelProps.session,M(),z())},children:"运行测试"}),null),e.effect(()=>a.value=z()),r})(),e.createComponent(d.Show,{get when(){return f()?.lastTests},get fallback(){return be()},children:r=>[(()=>{var i=fe(),a=i.firstChild;a.firstChild;var s=a.nextSibling;s.firstChild;var l=s.nextSibling;l.firstChild;var $=l.nextSibling;return $.firstChild,e.insert(a,()=>r().passed,null),e.insert(s,()=>r().failed,null),e.insert(l,()=>r().skipped,null),e.insert($,()=>r().total,null),e.insert(i,e.createComponent(d.Show,{get when(){return r().durationSeconds>0},get children(){var g=ge(),_=g.firstChild,A=_.nextSibling;return A.nextSibling,e.insert(g,()=>r().durationSeconds.toFixed(1),A),g}}),null),e.effect(()=>e.setAttribute(s,"data-tone",r().failed>0?"danger":void 0)),i})(),(()=>{var i=q();return e.insert(i,()=>r().message),e.effect(()=>e.setAttribute(i,"data-tone",r().allPassed?"success":"danger")),i})(),e.createComponent(d.Show,{get when(){return r().failures.length>0},get children(){var i=L();return e.insert(i,e.createComponent(d.For,{get each(){return r().failures},children:a=>(()=>{var s=ye(),l=s.firstChild,$=l.firstChild;return e.insert($,()=>a.name||a.fullName),e.insert(l,e.createComponent(b.ui.Button,{variant:"ghost",size:"small",icon:"prompt",onClick:()=>p(a),children:"发给 AI 修复"}),null),e.insert(s,e.createComponent(d.Show,{get when(){return e.memo(()=>!!a.fullName)()&&a.fullName!==a.name},get children(){var g=me();return e.insert(g,()=>a.fullName),g}}),null),e.insert(s,e.createComponent(d.Show,{get when(){return a.message},get children(){var g=K();return e.insert(g,()=>a.message),g}}),null),e.insert(s,e.createComponent(d.Show,{get when(){return a.stackTrace},get children(){var g=he();return e.insert(g,()=>a.stackTrace),g}}),null),s})()})),i}})]})]}}),null),e.insert(x,e.createComponent(d.Show,{get when(){return v()==="gate"},get children(){return[(()=>{var r=ne();return e.insert(r,e.createComponent(b.ui.Button,{variant:"contrast",size:"small",icon:"shield",get busy(){return f()?.busyAction==="gate"},get disabled(){return P()},onClick:()=>{t.onRunGate(t.panelProps.session)},children:"运行代码变更校验"}),null),e.insert(r,e.createComponent(d.Show,{get when(){return e.memo(()=>!!f()?.lastGate)()&&!f()?.lastGate?.passed},get children(){return e.createComponent(b.ui.Button,{variant:"neutral",size:"small",icon:"prompt",onClick:u,children:"发给 AI 修复"})}}),null),r})(),e.createComponent(d.Show,{get when(){return f()?.lastGate},get fallback(){return ve()},children:r=>[(()=>{var i=we(),a=i.firstChild;return e.insert(a,()=>r().passed?"门禁通过 (PASS)":"门禁未通过 (FAIL)"),e.insert(i,e.createComponent(d.Show,{get when(){return r().fallbackUsed},get children(){return $e()}}),null),e.insert(i,e.createComponent(d.Show,{get when(){return r().failedStage},children:s=>(()=>{var l=Ce();return l.firstChild,e.insert(l,s,null),l})()}),null),e.effect(()=>e.setAttribute(a,"data-tone",r().passed?"success":"danger")),i})(),(()=>{var i=q();return e.insert(i,()=>r().summary),e.effect(()=>e.setAttribute(i,"data-tone",r().passed?"success":"danger")),i})(),e.createComponent(d.Show,{get when(){return r().steps.length>0},get children(){var i=L();return e.insert(i,e.createComponent(d.For,{get each(){return r().steps},children:a=>(()=>{var s=xe(),l=s.firstChild,$=l.firstChild,g=l.nextSibling;return e.insert($,()=>a.step),e.insert(l,e.createComponent(d.Show,{get when(){return a.detail},get children(){var _=K();return e.insert(_,()=>a.detail),_}}),null),e.insert(g,()=>a.status),e.effect(()=>e.setAttribute(g,"data-tone",a.status==="completed"?"success":a.status==="failed"?"danger":"warning")),s})()})),i}}),e.createComponent(d.Show,{get when(){return r().consoleErrors.length>0},get children(){var i=L();return e.insert(i,e.createComponent(d.For,{get each(){return r().consoleErrors},children:a=>(()=>{var s=_e(),l=s.firstChild,$=l.nextSibling;return e.insert(l,()=>a.file||"Console",null),e.insert(l,(()=>{var g=e.memo(()=>a.line>0);return()=>g()?`:${a.line}`:""})(),null),e.insert(l,(()=>{var g=e.memo(()=>!!a.errorCode);return()=>g()?` [${a.errorCode}]`:""})(),null),e.insert($,()=>a.message),s})()})),i}})]})]}}),null),x})()]}}),null),e.effect(()=>e.setAttribute(k,"data-state",w())),n})()}const Te=E.Plugin.define({setup(t){t.add(E.Style,Se);const[b,v]=Q.createStore({}),C=new Set,S=o=>(o?.server.client??t.client).rpc(Y),U=(o,c)=>({...o?.location?{location:o.location}:{},...c?{signal:c}:{}}),M=async(o,c)=>{const p=o.directory;if(p)try{const u=await S(o).getState({directory:p},U(o,c));if(c?.aborted||t.signal.aborted)return;j(u)&&v(p,u)}catch{}},G=o=>{const c=`${o.server.id}
${o.directory}`;C.has(c)||(C.add(c),M(o,t.signal))};E.createKeyed(()=>{const o=t.sessions.current();if(o)return{directory:o.directory,serverId:o.server.id,session:o}},o=>{const c=new AbortController;d.onCleanup(()=>c.abort()),M(o.session,c.signal);const u=S(o.session).events.on("statusChanged",w=>{const n=Ae(w.data);n&&v(n.directory,n.state)},{signal:c.signal});d.onCleanup(()=>u())},{equals:(o,c)=>o.directory===c.directory&&o.serverId===c.serverId});const z=async o=>{const c=o.directory,p=t.toast.show({title:"正在刷新 Unity Editor 状态...",variant:"loading",persistent:!0});try{const u=await S(o).refreshEditor({directory:c},U(o,t.signal));p.dismiss(),j(u)&&(v(c,u),t.toast.show({title:u.editorConnected?"Unity Editor 已连接":"Unity Editor 离线",description:u.editorVersion?`Unity ${u.editorVersion}`:void 0,variant:u.editorConnected?"success":"default"}))}catch(u){p.dismiss(),t.toast.show({title:"刷新 Unity 状态失败",description:u instanceof Error?u.message:String(u),variant:"error"})}},I=async(o,c="dotnet")=>{const p=o.directory,u=t.toast.show({title:`正在运行编译诊断 (${c})...`,variant:"loading",persistent:!0});try{const w=await S(o).runDiagnose({directory:p,mode:c,maxDiagnostics:100},U(o,t.signal));if(u.dismiss(),j(w)){v(p,w);const n=w.lastDiagnose,h=n?.errorCount??0;t.toast.show({title:h>0?`编译诊断发现 ${h} 个错误`:"编译诊断通过（0 错误）",description:n?.summary,variant:h>0?"error":"success",actions:[{label:"查看面板",run:()=>t.layout.open(`${t.id}:unity`,o)}]})}}catch(w){u.dismiss(),t.toast.show({title:"编译诊断失败",description:w instanceof Error?w.message:String(w),variant:"error"})}},f=async(o,c="EditMode",p="")=>{const u=o.directory,w=t.toast.show({title:`正在运行 Unity ${c} 测试...`,variant:"loading",persistent:!0});try{const n=p.trim(),h=await S(o).runTests({directory:u,testMode:c,...n?{filter:n}:{}},U(o,t.signal));if(w.dismiss(),j(h)){v(u,h);const y=h.lastTests;t.toast.show({title:y?.allPassed?`Unity ${c} 测试通过 (${y.passed}/${y.total})`:`Unity ${c} 测试未通过`,description:y?.message,variant:y?.allPassed?"success":"error",actions:[{label:"查看详情",run:()=>t.layout.open(`${t.id}:unity`,o)}]})}}catch(n){w.dismiss(),t.toast.show({title:"运行 Unity 测试失败",description:n instanceof Error?n.message:String(n),variant:"error"})}},P=async o=>{const c=o.directory,p=t.toast.show({title:"正在运行门禁校验 (Gate)...",variant:"loading",persistent:!0});try{const u=await S(o).runGate({directory:c},U(o,t.signal));if(p.dismiss(),j(u)){v(c,u);const w=u.lastGate;t.toast.show({title:w?.passed?"代码变更门禁校验通过":"代码变更门禁校验未通过",description:w?.summary,variant:w?.passed?"success":"error",actions:[{label:"查看详情",run:()=>t.layout.open(`${t.id}:unity`,o)}]})}}catch(u){p.dismiss(),t.toast.show({title:"门禁校验失败",description:u instanceof Error?u.message:String(u),variant:"error"})}};t.add(E.ComposerPill,{id:"unity-status",show(o){const c=o.session;G(c);const p=b[c.directory];if(!p||!p.isUnityProject)return;const{label:u,tone:w}=Ue(p);return{label:u,icon:"cube",tone:w,title:"BDTool Unity 工程状态",rows:[{id:"open-panel",label:"打开 BDTool Unity 面板",icon:"sidebar",run:()=>t.layout.open(`${t.id}:unity`,c)},{id:"diagnose-dotnet",label:"离线编译诊断 (dotnet)",icon:"console",detail:p.lastDiagnose?`${p.lastDiagnose.errorCount} 错`:void 0,run:()=>{I(c,"dotnet")}},{id:"run-editmode-tests",label:"运行 EditMode 测试",icon:"flask",detail:p.lastTests?`${p.lastTests.passed}/${p.lastTests.total}`:void 0,run:()=>{f(c,"EditMode")}},{id:"run-gate",label:"运行门禁校验 (Gate)",icon:"shield",detail:p.lastGate?p.lastGate.passed?"通过":"未通过":void 0,run:()=>{P(c)}},{id:"refresh-editor",label:"刷新 Unity Editor 连接",icon:"refresh",detail:p.editorConnected?"在线":"离线",run:()=>{z(c)}}]}}});const F={id:"unity",title:"BDTool Unity",closable:"hover"};t.add(E.Panel,{id:"unity",region:"side",width:440,list(o){return o.open.includes("unity")?[F]:[]},render(o){return G(o.session),e.createComponent(Pe,{ctx:t,panelProps:o,getState:c=>b[c],onRefresh:z,onDiagnose:I,onRunTests:f,onRunGate:P})}}),t.add(E.Command,{id:"open-panel",title:"打开 BDTool Unity 面板",description:"查看 Unity 编译诊断、测试与代码变更门禁",keywords:"unity bdtool compile diagnose test gate",group:"Unity",section:"session",slash:{name:"unity"},run(){const o=t.sessions.current();if(!o){t.toast.show({title:"请先打开一个会话再启动 BDTool Unity 面板",variant:"default"});return}t.layout.open(`${t.id}:unity`,o)}})}});e.delegateEvents(["click","input"]);exports.default=Te;
