<#
.SYNOPSIS
    Generate a self-contained HTML dashboard (bench/report.html) from bench/results.json, charting
    OpenDrone benchmark performance over time, per commit. Normally invoked by Benchmark.ps1, but can
    be run standalone to rebuild the report from the stored results.

.EXAMPLE
    powershell -ExecutionPolicy Bypass -File bench/Write-Report.ps1
#>
[CmdletBinding()]
param(
    [string]$ResultsPath = (Join-Path $PSScriptRoot "results.json"),
    [string]$OutPath     = (Join-Path $PSScriptRoot "report.html")
)

$ErrorActionPreference = "Stop"

# Embed the stored JSON as-is: it is already a valid array, and re-serializing through PS 5.1's
# ConvertTo-Json mangles it (wraps single elements as {"value":..,"Count":..}). Just read the raw text.
$json = "[]"
$count = 0
if (Test-Path $ResultsPath) {
    $raw = (Get-Content $ResultsPath -Raw).TrimStart([char]0xFEFF).Trim()
    if ($raw) { $json = $raw }
    try { $parsed = $raw | ConvertFrom-Json; $count = @($parsed).Count } catch { $count = 0 }
}
$json = $json -replace '</', '<\/'   # keep a commit subject with "</script>" from breaking the page

$template = @'
<!doctype html>
<html lang="en">
<head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width, initial-scale=1">
<title>OpenDrone - Performance over time</title>
<style>
  :root{ color-scheme:light dark; --bg:#ffffff; --fg:#14181d; --muted:#6b7280; --grid:#e6e8eb;
         --card:#f7f8fa; --line:#d7dade; --cpu:#2f6fed; --gpu:#e0662a; }
  @media (prefers-color-scheme:dark){ :root{ --bg:#0e1116; --fg:#e6e8eb; --muted:#9aa2ad;
         --grid:#222a33; --card:#151a21; --line:#2a323b; --cpu:#5b8cff; --gpu:#ff8a4c; } }
  *{ box-sizing:border-box; }
  body{ margin:0; font:14px/1.5 system-ui,"Segoe UI",Roboto,sans-serif; background:var(--bg); color:var(--fg); }
  .wrap{ max-width:1120px; margin:0 auto; padding:30px 20px 70px; }
  h1{ font-size:22px; margin:0 0 4px; letter-spacing:.2px; }
  .sub{ color:var(--muted); margin:0 0 26px; font-size:13px; }
  .grid{ display:grid; grid-template-columns:1fr 1fr; gap:18px; }
  @media (max-width:780px){ .grid{ grid-template-columns:1fr; } }
  .card{ background:var(--card); border:1px solid var(--line); border-radius:12px; padding:14px 16px 10px; }
  .card h2{ font-size:13px; margin:0 0 10px; font-weight:600; color:var(--fg); }
  .legend{ display:flex; gap:18px; font-size:12px; color:var(--muted); margin:6px 2px 2px; }
  .dot{ display:inline-block; width:9px; height:9px; border-radius:50%; margin-right:6px; vertical-align:middle; }
  svg{ width:100%; height:auto; display:block; overflow:visible; }
  table{ width:100%; border-collapse:collapse; font-size:12.5px; margin-top:8px; }
  th,td{ text-align:right; padding:7px 8px; border-bottom:1px solid var(--line); white-space:nowrap; }
  th:first-child,td:first-child,th:nth-child(2),td:nth-child(2){ text-align:left; }
  th{ color:var(--muted); font-weight:600; }
  td.subj{ max-width:300px; overflow:hidden; text-overflow:ellipsis; color:var(--muted); }
  .empty{ color:var(--muted); padding:44px; text-align:center; }
  code{ font:12px ui-monospace,Consolas,monospace; }
</style>
</head>
<body>
<div class="wrap">
  <h1>OpenDrone &middot; Performance over time</h1>
  <p class="sub" id="sub"></p>
  <div class="grid">
    <div class="card"><h2>Avg frame time (ms) &mdash; lower is better</h2><div id="c_ms"></div>
      <div class="legend"><span><span class="dot" style="background:var(--cpu)"></span>CPU (headless)</span><span><span class="dot" style="background:var(--gpu)"></span>GPU (windowed)</span></div></div>
    <div class="card"><h2>Avg FPS &mdash; higher is better</h2><div id="c_fps"></div>
      <div class="legend"><span><span class="dot" style="background:var(--cpu)"></span>CPU</span><span><span class="dot" style="background:var(--gpu)"></span>GPU</span></div></div>
    <div class="card"><h2>GPU render time (ms/frame) &mdash; lower is better</h2><div id="c_gpu"></div>
      <div class="legend"><span><span class="dot" style="background:var(--gpu)"></span>GPU main viewport</span></div></div>
    <div class="card"><h2>1% low FPS (from p99 frame) &mdash; higher is better</h2><div id="c_low"></div>
      <div class="legend"><span><span class="dot" style="background:var(--cpu)"></span>CPU</span><span><span class="dot" style="background:var(--gpu)"></span>GPU</span></div></div>
  </div>
  <div class="card" style="margin-top:20px"><h2>3 slowest frames per run (ms) &mdash; lower is better</h2><div id="c_w3"></div>
    <div class="legend"><span><span class="dot" style="background:#e0662a"></span>slowest</span><span><span class="dot" style="background:#c9a227"></span>2nd</span><span><span class="dot" style="background:#8a93a0"></span>3rd</span></div></div>
  <div class="card" style="margin-top:20px"><h2>Runs (newest first)</h2><div id="tbl"></div></div>
</div>
<script>
const DATA = /*DATA*/;
const CPU = getComputedStyle(document.documentElement).getPropertyValue('--cpu').trim() || '#2f6fed';
const GPU = getComputedStyle(document.documentElement).getPropertyValue('--gpu').trim() || '#e0662a';
const r2 = v => v==null ? null : Math.round(v*100)/100;
const pick = (run,pass,f) => run[pass] && run[pass][f]!=null ? run[pass][f] : null;
// the run's 3 slowest frames, "ms@altitude" each, from whichever pass recorded them
function worst3str(d){
  const w = (d.gpu && d.gpu.worst3) || (d.cpu && d.cpu.worst3);
  if(!w || !w.length) return '-';
  return w.map(x => `${r2(x.ms)}@${Math.round(x.alt)}m`).join(' / ');
}

// Committed runs render as filled dots on a solid line; uncommitted (dirty working-tree) runs render
// as hollow rings on a dashed segment - so you can eyeball WIP against committed history without committing.
function chart(id, labels, dirty, series, unit){
  const el = document.getElementById(id);
  const flat = [].concat(...series.map(s=>s.values.filter(v=>v!=null)));
  if(!flat.length){ el.innerHTML='<div class="empty">no data yet</div>'; return; }
  const W=470,H=210,pL=46,pR=14,pT=12,pB=32;
  let max=Math.max(...flat), min=Math.min(...flat,0); if(max===min) max=min+1;
  max += (max-min)*0.08;
  const n=labels.length;
  const X=i=> pL + (n<=1?(W-pL-pR)/2:i*(W-pL-pR)/(n-1));
  const Y=v=> pT + (1-(v-min)/(max-min))*(H-pT-pB);
  let s=`<svg viewBox="0 0 ${W} ${H}">`;
  for(let g=0; g<=4; g++){ const gv=min+(max-min)*g/4, gy=Y(gv);
    s+=`<line x1="${pL}" y1="${gy}" x2="${W-pR}" y2="${gy}" stroke="var(--grid)" stroke-width="1"/>`;
    s+=`<text x="${pL-7}" y="${gy+3}" text-anchor="end" font-size="10" fill="var(--muted)">${r2(gv)}</text>`; }
  const step=Math.max(1,Math.ceil(n/8));
  for(let i=0;i<n;i+=step){ s+=`<text x="${X(i)}" y="${H-pB+16}" text-anchor="middle" font-size="9" fill="var(--muted)">${labels[i]}</text>`; }
  for(const ser of series){
    // draw each segment; dash it when either endpoint is uncommitted
    let px=null, py=null;
    ser.values.forEach((v,i)=>{
      if(v==null){ px=null; return; }
      const cx=X(i), cy=Y(v);
      if(px!=null){ const dash=(dirty[i]||dirty[i-1])?' stroke-dasharray="4 3"':'';
        s+=`<line x1="${px.toFixed(1)}" y1="${py.toFixed(1)}" x2="${cx.toFixed(1)}" y2="${cy.toFixed(1)}" stroke="${ser.color}" stroke-width="2"${dash}/>`; }
      px=cx; py=cy;
    });
    ser.values.forEach((v,i)=>{ if(v==null)return;
      const tag=labels[i]+(dirty[i]?' (uncommitted)':'');
      s+= dirty[i]
        ? `<circle cx="${X(i).toFixed(1)}" cy="${Y(v).toFixed(1)}" r="3.2" fill="var(--card)" stroke="${ser.color}" stroke-width="1.8"><title>${tag} - ${r2(v)}${unit||''}</title></circle>`
        : `<circle cx="${X(i).toFixed(1)}" cy="${Y(v).toFixed(1)}" r="2.7" fill="${ser.color}"><title>${tag} - ${r2(v)}${unit||''}</title></circle>`;
    });
  }
  s+='</svg>'; el.innerHTML=s;
}

const labels = DATA.map(d => (d.commit||'?') + (d.dirty?'*':''));
const dirty  = DATA.map(d => !!d.dirty);
chart('c_ms',  labels, dirty, [{color:CPU,values:DATA.map(d=>pick(d,'cpu','avg_ms'))},{color:GPU,values:DATA.map(d=>pick(d,'gpu','avg_ms'))}], ' ms');
chart('c_fps', labels, dirty, [{color:CPU,values:DATA.map(d=>pick(d,'cpu','fps_avg'))},{color:GPU,values:DATA.map(d=>pick(d,'gpu','fps_avg'))}], ' fps');
chart('c_gpu', labels, dirty, [{color:GPU,values:DATA.map(d=>pick(d,'gpu','gpu_ms'))}], ' ms');
chart('c_low', labels, dirty, [{color:CPU,values:DATA.map(d=>pick(d,'cpu','fps_p99'))},{color:GPU,values:DATA.map(d=>pick(d,'gpu','fps_p99'))}], ' fps');
// the three slowest frames of each run (only runs recorded after the feature landed have this)
const w3 = i => DATA.map(d => { const w=(d.gpu&&d.gpu.worst3)||(d.cpu&&d.cpu.worst3); return w&&w[i]&&w[i].ms>0?w[i].ms:null; });
chart('c_w3', labels, dirty, [{color:'#e0662a',values:w3(0)},{color:'#c9a227',values:w3(1)},{color:'#8a93a0',values:w3(2)}], ' ms');

const last = [...DATA].reverse().find(d=>d.gpu && d.gpu.adapter);
document.getElementById('sub').innerHTML =
  `${DATA.length} run(s)` + (last ? ` &middot; GPU: <code>${last.gpu.adapter}</code>` : '') +
  (DATA.length ? ` &middot; latest <code>${labels[labels.length-1]}</code>` : '') +
  ' &middot; filled = committed, hollow<code>*</code> = uncommitted working tree';

const tbl = document.getElementById('tbl');
if(!DATA.length){ tbl.innerHTML='<div class="empty">Run <code>Benchmark.ps1</code> to record a run.</div>'; }
else{
  let h='<table><thead><tr><th>when</th><th>commit</th><th>subject</th><th>CPU ms</th><th>CPU fps</th><th>GPU ms</th><th>GPU fps</th><th>GPU render ms</th><th>3 slowest (ms@alt)</th></tr></thead><tbody>';
  [...DATA].reverse().forEach(d=>{
    const when=(d.timestamp||'').replace('T',' ').replace('Z','').slice(0,16);
    h+=`<tr><td>${when}</td><td><code>${(d.commit||'?')+(d.dirty?'*':'')}</code></td><td class="subj" title="${(d.subject||'').replace(/"/g,'&quot;')}">${d.subject||''}</td>`+
       `<td>${r2(pick(d,'cpu','avg_ms'))??'-'}</td><td>${Math.round(pick(d,'cpu','fps_avg')||0)||'-'}</td>`+
       `<td>${r2(pick(d,'gpu','avg_ms'))??'-'}</td><td>${Math.round(pick(d,'gpu','fps_avg')||0)||'-'}</td>`+
       `<td>${r2(pick(d,'gpu','gpu_ms'))??'-'}</td><td>${worst3str(d)}</td></tr>`;
  });
  tbl.innerHTML=h+'</tbody></table>';
}
</script>
</body>
</html>
'@

$html = $template.Replace('/*DATA*/', $json)
$dir = Split-Path -Parent $OutPath
if ($dir -and -not (Test-Path $dir)) { New-Item -ItemType Directory -Path $dir | Out-Null }
$html | Out-File $OutPath -Encoding utf8
Write-Host "Wrote $OutPath ($count run(s))"
