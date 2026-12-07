import assert from 'node:assert/strict';
import {spawn} from 'node:child_process';
import {createHash} from 'node:crypto';
import {existsSync} from 'node:fs';
import {lstat,mkdir,mkdtemp,readFile,readdir,realpath,writeFile} from 'node:fs/promises';
import {tmpdir} from 'node:os';
import path from 'node:path';
import {inflateSync} from 'node:zlib';

// This exports source assets only. Desktop/installer integration and OS icon checks
// belong to F12/S16 and must not be inferred from successful rasterization.
const root=path.resolve(import.meta.dirname,'..');
const sourceDirectory=path.join(root,'docs/assets/chipdeck');
const manifestPath=path.join(sourceDirectory,'manifest.json');
const pngSignature=Buffer.from([137,80,78,71,13,10,26,10]);
const hash=bytes=>createHash('sha256').update(bytes).digest('hex');
const delay=ms=>new Promise(resolve=>setTimeout(resolve,ms));

function argumentsFrom(argv){
 const result={};
 for(let i=0;i<argv.length;i++){
  const key=argv[i];
  if(!['--output-dir','--metadata','--contact-sheet','--browser','--python'].includes(key)||result[key]||!argv[i+1]||argv[i+1].startsWith('--'))throw Error(`Invalid or duplicate argument: ${key}`);
  result[key]=path.resolve(argv[++i]);
 }
 for(const key of ['--output-dir','--metadata','--contact-sheet'])if(!result[key])throw Error(`Required: ${key}. Usage: node scripts/export-chipdeck-brand.mjs --output-dir <empty-directory> --metadata <new-json-file> --contact-sheet <new-png-file> [--browser <chromium-executable> | --python <python-with-pymupdf-and-pillow>]`);
 if(result['--browser']&&result['--python'])throw Error('Choose one renderer: --browser or --python');
 return result;
}

async function assertPlainPath(target){
 const absolute=path.resolve(target);
 const parsed=path.parse(absolute);
 let current=parsed.root;
 for(const part of absolute.slice(parsed.root.length).split(path.sep).filter(Boolean)){
  current=path.join(current,part);
  let stat;
  try{stat=await lstat(current);}catch(error){if(error.code==='ENOENT')continue;throw error;}
  if(stat.isSymbolicLink())throw Error(`Refusing symbolic link/reparse path: ${current}`);
  const resolved=await realpath(current);
  const normalize=value=>process.platform==='win32'?path.resolve(value).toLowerCase():path.resolve(value);
  if(normalize(resolved)!==normalize(current))throw Error(`Refusing redirected/reparse path: ${current}`);
 }
}

async function reserveDestination(outputDirectory,metadataPath,contactSheetPath){
 for(const target of [outputDirectory,metadataPath,contactSheetPath])await assertPlainPath(target);
 if(metadataPath===contactSheetPath)throw Error('Metadata and contact sheet paths must differ');
 for(const target of [metadataPath,contactSheetPath])if(existsSync(target))throw Error(`Refusing existing evidence file: ${target}`);
 if(existsSync(outputDirectory)){
  if(!(await lstat(outputDirectory)).isDirectory()||(await readdir(outputDirectory)).length)throw Error(`Output directory must be absent or empty: ${outputDirectory}`);
 }
 // Never replace a previous export or recursively delete evidence/profile data.
 await mkdir(outputDirectory,{recursive:true});
 for(const target of [metadataPath,contactSheetPath])await mkdir(path.dirname(target),{recursive:true});
}

function exportJobs(manifest){
 assert.equal(manifest.schemaVersion,1,'Unsupported brand manifest schema');
 assert.equal(manifest.sourceStatus,'original-vector-design','Expected original project artwork');
 const entries=manifest.exports;
 const validateSizes=(sizes,max)=>{
  assert.ok(Array.isArray(sizes)&&sizes.length>0&&sizes.length<=32,'Expected bounded sizes');
  assert.equal(new Set(sizes).size,sizes.length,'Duplicate sizes');
  for(const size of sizes)assert.ok(Number.isInteger(size)&&size>=16&&size<=max,`Invalid icon size: ${size}`);
 };
 validateSizes(entries.appPng.sizes,1024);validateSizes(entries.trayPng.sizes,1024);validateSizes(entries.windowsIcon.sizes,256);
 assert.ok(Number.isInteger(entries.smallSourceAtOrBelow)&&entries.smallSourceAtOrBelow>=16&&entries.smallSourceAtOrBelow<=24,'Invalid small-source threshold');
 assert.equal(entries.trayPng.patterns.length,2,'Expected light and dark tray patterns');
 const jobs=entries.appPng.sizes.map(size=>({path:entries.appPng.pattern.replace('{size}',size),size,source:size<=entries.smallSourceAtOrBelow?'small':'light',usage:'application'}));
 entries.trayPng.patterns.forEach((pattern,index)=>{
  const color=index===0?manifest.colors.ink:manifest.colors.mint;
  assert.match(color,/^#[0-9a-f]{6}$/i,'Expected explicit opaque tray foreground');
  for(const size of entries.trayPng.sizes)jobs.push({path:pattern.replace('{size}',size),size,source:'monochrome',foreground:color,usage:index===0?'light-background-tray':'dark-background-tray'});
 });
 const filenames=[...jobs.map(job=>job.path),entries.windowsIcon.path];
 for(const name of filenames)assert.match(name,/^[a-z0-9][a-z0-9.-]*\.(png|ico)$/,'Export must be a simple filename');
 assert.equal(new Set(filenames).size,filenames.length,'Duplicate export filename');
 for(const size of entries.windowsIcon.sizes)assert.ok(jobs.some(job=>job.usage==='application'&&job.size===size),`Missing ICO source size ${size}`);
 return jobs;
}

function crc32(bytes){
 let crc=0xffffffff;
 for(const value of bytes){crc^=value;for(let bit=0;bit<8;bit++)crc=(crc>>>1)^((crc&1)?0xedb88320:0);}
 return (crc^0xffffffff)>>>0;
}

function inspectPng(bytes,expectedSize,{requireTransparency=true}={}){
 assert.ok(bytes.subarray(0,8).equals(pngSignature),'Invalid PNG signature');
 let offset=8;let width;let height;const compressed=[];let ended=false;let sawHeader=false;
 while(offset<bytes.length){
  assert.ok(offset+12<=bytes.length,'Truncated PNG chunk');
  const length=bytes.readUInt32BE(offset);const end=offset+12+length;
  assert.ok(end<=bytes.length,'PNG chunk exceeds file');
  const type=bytes.toString('ascii',offset+4,offset+8);const data=bytes.subarray(offset+8,end-4);
  assert.equal(crc32(bytes.subarray(offset+4,end-4)),bytes.readUInt32BE(end-4),`Invalid PNG ${type} CRC`);
  if(type==='IHDR'){
   assert.ok(!sawHeader&&offset===8&&length===13,'Invalid PNG header ordering');sawHeader=true;
   width=data.readUInt32BE(0);height=data.readUInt32BE(4);
   if(expectedSize!==undefined){assert.equal(width,expectedSize);assert.equal(height,expectedSize);}
   assert.equal(data[8],8,'Expected 8-bit PNG');assert.equal(data[9],6,'Expected RGBA PNG');
   assert.deepEqual([...data.subarray(10)],[0,0,0],'Expected standard, non-interlaced PNG');
  }else if(type==='IDAT')compressed.push(data);
  else if(type==='IEND'){assert.equal(length,0);assert.equal(end,bytes.length,'Trailing PNG bytes');ended=true;}
  offset=end;
 }
 assert.ok(sawHeader&&ended&&compressed.length,'Missing required PNG chunks');
 const stride=width*4;const decoded=inflateSync(Buffer.concat(compressed),{maxOutputLength:(stride+1)*height});
 assert.equal(decoded.length,(stride+1)*height,'Invalid PNG payload size');
 const pixels=Buffer.alloc(stride*height);
 const paeth=(a,b,c)=>{const p=a+b-c;const pa=Math.abs(p-a);const pb=Math.abs(p-b);const pc=Math.abs(p-c);return pa<=pb&&pa<=pc?a:pb<=pc?b:c;};
 for(let y=0;y<height;y++){
  const filter=decoded[y*(stride+1)];assert.ok(filter<=4,'Invalid PNG filter');
  for(let x=0;x<stride;x++){
   const left=x>=4?pixels[y*stride+x-4]:0;const above=y?pixels[(y-1)*stride+x]:0;const corner=y&&x>=4?pixels[(y-1)*stride+x-4]:0;
   const prediction=[0,left,above,Math.floor((left+above)/2),paeth(left,above,corner)][filter];
   pixels[y*stride+x]=(decoded[y*(stride+1)+1+x]+prediction)&255;
  }
 }
 let transparentPixels=0;let opaquePixels=0;let antialiasedPixels=0;
 for(let i=3;i<pixels.length;i+=4){if(pixels[i]===0)transparentPixels++;else if(pixels[i]===255)opaquePixels++;else antialiasedPixels++;}
 if(requireTransparency){
  assert.ok(transparentPixels>0&&opaquePixels>0&&antialiasedPixels>0,'Expected transparent space, solid artwork and antialiased edges');
  for(const index of [0,width-1,(height-1)*width,width*height-1])assert.equal(pixels[index*4+3],0,'PNG corner must be transparent');
 }
 return {width,height,bitDepth:8,colorType:'RGBA',transparentPixels,opaquePixels,antialiasedPixels};
}

function createIco(frames){
 const header=Buffer.alloc(6+16*frames.length);header.writeUInt16LE(1,2);header.writeUInt16LE(frames.length,4);
 let offset=header.length;
 frames.forEach(({size,bytes},index)=>{
  const entry=6+index*16;header[entry]=size===256?0:size;header[entry+1]=size===256?0:size;
  header.writeUInt16LE(1,entry+4);header.writeUInt16LE(32,entry+6);header.writeUInt32LE(bytes.length,entry+8);header.writeUInt32LE(offset,entry+12);offset+=bytes.length;
 });
 return Buffer.concat([header,...frames.map(frame=>frame.bytes)]);
}

function inspectIco(bytes,frames){
 assert.equal(bytes.readUInt16LE(0),0);assert.equal(bytes.readUInt16LE(2),1);assert.equal(bytes.readUInt16LE(4),frames.length);
 let expectedOffset=6+16*frames.length;
 const results=frames.map((frame,index)=>{
  const entry=6+index*16;assert.equal(bytes[entry]||256,frame.size);assert.equal(bytes[entry+1]||256,frame.size);
  assert.equal(bytes[entry+2],0);assert.equal(bytes[entry+3],0);assert.equal(bytes.readUInt16LE(entry+4),1);assert.equal(bytes.readUInt16LE(entry+6),32);
  const length=bytes.readUInt32LE(entry+8);const offset=bytes.readUInt32LE(entry+12);
  assert.equal(offset,expectedOffset);assert.equal(length,frame.bytes.length);
  const png=bytes.subarray(offset,offset+length);assert.ok(png.equals(frame.bytes),'ICO frame differs from exported PNG');
  const inspection=inspectPng(png,frame.size);expectedOffset+=length;
  return {size:frame.size,offset,bytes:length,sha256:hash(png),...inspection};
 });
 assert.equal(expectedOffset,bytes.length,'Trailing or missing ICO data');return results;
}

async function openRenderer(executable){
 const profile=await mkdtemp(path.join(tmpdir(),'AgentLauncher-tests-ChipDeck-brand-'));
 const browser=spawn(executable,['--headless=new','--disable-gpu','--disable-background-networking','--disable-component-update','--disable-default-apps','--disable-extensions','--disable-sync','--metrics-recording-only','--no-first-run','--no-default-browser-check','--force-color-profile=srgb','--remote-debugging-address=127.0.0.1','--remote-debugging-port=0',`--user-data-dir=${profile}`,'about:blank'],{windowsHide:true,stdio:['ignore','ignore','pipe']});
 let websocket;let serial=0;let closing=false;let failure;let stderr='';const pending=new Map();
 const fail=error=>{failure??=error;for(const request of pending.values())request.reject(failure);pending.clear();};
 browser.stderr.on('data',chunk=>{stderr=(stderr+chunk.toString()).slice(-16384);});
 browser.once('error',error=>fail(error));browser.once('exit',(code,signal)=>{if(!closing)fail(Error(`Browser exited unexpectedly: ${code}/${signal}`));});
 const stop=async()=>{
  closing=true;websocket?.close();
  if(browser.exitCode===null&&browser.signalCode===null){
   const exited=new Promise(resolve=>browser.once('exit',resolve));browser.kill();
   await Promise.race([exited,delay(5000)]);
  }
 };
 try{
  let port;
  for(let attempt=0;attempt<100;attempt++){
   if(failure)throw failure;
   try{port=(await readFile(path.join(profile,'DevToolsActivePort'),'utf8')).split('\n')[0];break;}catch(error){if(error.code!=='ENOENT')throw error;await delay(100);}
  }
  if(!port||!/^\d+$/.test(port))throw Error('Isolated headless browser startup timed out');
  const response=await fetch(`http://127.0.0.1:${port}/json/list`,{signal:AbortSignal.timeout(10000)});
  if(!response.ok)throw Error(`Browser target discovery failed: ${response.status}`);
  const target=(await response.json()).find(item=>item.type==='page');assert.ok(target,'No browser page target');
  const address=new URL(target.webSocketDebuggerUrl);assert.ok(['127.0.0.1','localhost','[::1]'].includes(address.hostname),'Browser CDP must be local');
  websocket=new WebSocket(address);
  websocket.addEventListener('message',event=>{
   try{
    const message=JSON.parse(event.data);if(message.method==='Inspector.targetCrashed')throw Error('Brand renderer crashed');
    const request=pending.get(message.id);if(request){pending.delete(message.id);if(message.error)request.reject(Error(message.error.message));else request.resolve(message.result);}
   }catch(error){fail(error);}
  });
  websocket.addEventListener('close',()=>{if(!closing)fail(Error('Brand renderer connection closed'));});
  websocket.addEventListener('error',()=>fail(Error('Brand renderer connection error')));
  await new Promise((resolve,reject)=>{
   const timeout=setTimeout(()=>reject(Error('Browser CDP connection timed out')),10000);
   websocket.addEventListener('open',()=>{clearTimeout(timeout);resolve();},{once:true});
   websocket.addEventListener('error',()=>{clearTimeout(timeout);reject(Error('Browser CDP could not open'));},{once:true});
  });
  const send=async(method,params={})=>{
   if(failure)throw failure;
   const id=++serial;
   return await new Promise((resolve,reject)=>{
    const timer=setTimeout(()=>{pending.delete(id);reject(Error(`CDP timeout: ${method}`));},15000);
    const request={resolve:value=>{clearTimeout(timer);resolve(value);},reject:error=>{clearTimeout(timer);reject(error);}};pending.set(id,request);
    try{websocket.send(JSON.stringify({id,method,params}));}catch(error){pending.delete(id);request.reject(error);}
   });
  };
  const evaluate=async expression=>{
   const result=await send('Runtime.evaluate',{expression,returnByValue:true,awaitPromise:true});
   if(result.exceptionDetails)throw Error(JSON.stringify(result.exceptionDetails));return result.result.value;
  };
  const version=await send('Browser.getVersion');await send('Network.enable');
  await send('Network.emulateNetworkConditions',{offline:true,latency:0,downloadThroughput:0,uploadThroughput:0});
  return {profile,version,evaluate,stop,diagnostics:()=>stderr};
 }catch(error){await stop();throw Error(`${error.message}\nBrowser: ${executable}\nIsolated profile: ${profile}\n${stderr}`);}
}

async function renderPng(renderer,svg,size){
 if(renderer.renderPng)return renderer.renderPng(svg,size);
 const dataUrl=`data:image/svg+xml;base64,${Buffer.from(svg).toString('base64')}`;
 const data=await renderer.evaluate(`(async()=>{
  const image=new Image();image.src=${JSON.stringify(dataUrl)};await image.decode();
  const canvas=document.createElement('canvas');canvas.width=${size};canvas.height=${size};
  const context=canvas.getContext('2d',{alpha:true,colorSpace:'srgb'});context.clearRect(0,0,canvas.width,canvas.height);
  context.drawImage(image,0,0,canvas.width,canvas.height);return canvas.toDataURL('image/png').split(',')[1];
 })()`);
 return Buffer.from(data,'base64');
}

async function contactSheet(renderer,assets,sources){
 if(renderer.contactSheet)return renderer.contactSheet(assets,sources);
 const pictures=assets.filter(asset=>asset.path.endsWith('.png')&&asset.size<=256).map(asset=>({label:asset.path,size:asset.size,dark:asset.usage==='dark-background-tray',url:`data:image/png;base64,${asset.bytes.toString('base64')}`}));
 for(const name of ['light','dark','small','monochrome'])pictures.push({label:`source: ${name}`,size:96,dark:name==='dark',url:`data:image/svg+xml;base64,${Buffer.from(sources[name].text.replaceAll('currentColor',name==='dark'?'#8ce6d0':'#12343b')).toString('base64')}`});
 const encoded=await renderer.evaluate(`(async()=>{
  const pictures=${JSON.stringify(pictures)};const columns=5;const cellWidth=220;const cellHeight=330;
  const canvas=document.createElement('canvas');canvas.width=columns*cellWidth;canvas.height=140+Math.ceil(pictures.length/columns)*cellHeight;
  const context=canvas.getContext('2d',{alpha:true,colorSpace:'srgb'});context.fillStyle='#eef4f2';context.fillRect(0,0,canvas.width,canvas.height);
  context.fillStyle='#12343b';context.font='bold 30px sans-serif';context.fillText('芯舟 · ChipDeck',24,43);
  context.font='19px sans-serif';context.fillText('懂工程、能动手、有证据、长经验',24,76);
  context.font='15px sans-serif';context.fillText('Exported artwork preview · assets only · desktop / installer / OS integration pending',24,109);
  for(let i=0;i<pictures.length;i++){
   const picture=pictures[i];const x=(i%columns)*cellWidth;const y=140+Math.floor(i/columns)*cellHeight;
   context.fillStyle=picture.dark?'#12343b':'#ffffff';context.fillRect(x+8,y+8,cellWidth-16,cellHeight-16);
   const image=new Image();image.src=picture.url;await image.decode();const displayed=Math.min(picture.size,176);
   context.drawImage(image,x+(cellWidth-displayed)/2,y+34,displayed,displayed);
   if(picture.size<=32){context.imageSmoothingEnabled=false;context.drawImage(image,x+(cellWidth-128)/2,y+96,128,128);context.imageSmoothingEnabled=true;}
   context.fillStyle=picture.dark?'#f3faf8':'#12343b';context.font='14px sans-serif';context.fillText(picture.label,x+18,y+260);
   context.font='12px sans-serif';context.fillText(picture.size<=32?'Native size above · enlarged pixels below':picture.size>176?'Scaled to fit this sheet':'Native size',x+18,y+282);
  }
  return canvas.toDataURL('image/png').split(',')[1];
 })()`);
 return Buffer.from(encoded,'base64');
}

// Optional preinstalled renderer for environments where Chromium cannot start.
// This does not install, bundle, or copy PyMuPDF/Pillow into the product.
const pythonRenderer=String.raw`
import base64, io, json, os, sys
import pymupdf
import PIL
from PIL import Image, ImageDraw, ImageFont

request=json.load(sys.stdin)
def render(svg,size):
    with pymupdf.open(stream=svg.encode('utf-8'),filetype='svg') as document:
        page=document[0]
        pixmap=page.get_pixmap(matrix=pymupdf.Matrix(size/page.rect.width,size/page.rect.height),alpha=True)
        if pixmap.width!=size or pixmap.height!=size or pixmap.alpha!=1:
            raise ValueError('Unexpected SVG raster bounds or alpha')
        return pixmap.tobytes('png')

if request['action']=='version':
    result={'python':sys.version,'executable':sys.executable,'pymupdf':pymupdf.__version__,'mupdf':pymupdf.VersionFitz,'pillow':PIL.__version__}
elif request['action']=='render':
    result={'png':base64.b64encode(render(request['svg'],request['size'])).decode('ascii')}
elif request['action']=='sheet':
    pictures=request['pictures']
    for name,svg in request['sources'].items():
        pictures.append({'label':'source: '+name,'size':96,'dark':name=='dark','png':base64.b64encode(render(svg,96)).decode('ascii')})
    columns=5
    cell_width=220
    cell_height=330
    sheet=Image.new('RGBA',(columns*cell_width,140+((len(pictures)+columns-1)//columns)*cell_height),'#eef4f2')
    draw=ImageDraw.Draw(sheet)
    font_path=os.path.join(os.environ.get('WINDIR','C:/Windows'),'Fonts','msyh.ttc')
    def font(size):
        return ImageFont.truetype(font_path,size) if os.path.isfile(font_path) else ImageFont.load_default(size=size)
    draw.text((24,10),'芯舟 · ChipDeck',font=font(30),fill='#12343b')
    draw.text((24,55),'懂工程、能动手、有证据、长经验',font=font(19),fill='#12343b')
    draw.text((24,92),'Exported artwork preview | assets only | desktop / installer / OS integration pending',font=font(14),fill='#12343b')
    for i,picture in enumerate(pictures):
        x=(i%columns)*cell_width
        y=140+(i//columns)*cell_height
        draw.rectangle((x+8,y+8,x+cell_width-8,y+cell_height-8),fill='#12343b' if picture['dark'] else '#ffffff')
        image=Image.open(io.BytesIO(base64.b64decode(picture['png']))).convert('RGBA')
        displayed=min(picture['size'],176)
        sheet.alpha_composite(image.resize((displayed,displayed),Image.Resampling.LANCZOS),(x+(cell_width-displayed)//2,y+34))
        if picture['size']<=32:
            sheet.alpha_composite(image.resize((128,128),Image.Resampling.NEAREST),(x+(cell_width-128)//2,y+96))
        color='#f3faf8' if picture['dark'] else '#12343b'
        draw.text((x+18,y+252),picture['label'],font=font(14),fill=color)
        caption='Native size / enlarged pixels below' if picture['size']<=32 else 'Scaled to fit this sheet' if picture['size']>176 else 'Native size'
        draw.text((x+18,y+278),caption,font=font(11),fill=color)
    output=io.BytesIO()
    sheet.save(output,format='PNG',optimize=False)
    result={'png':base64.b64encode(output.getvalue()).decode('ascii'),'font':font_path if os.path.isfile(font_path) else 'Pillow default'}
else:
    raise ValueError('Unknown renderer action')
print(json.dumps(result))
`;

async function openPythonRenderer(executable){
 const invoke=async request=>await new Promise((resolve,reject)=>{
  const child=spawn(executable,['-I','-X','utf8','-c',pythonRenderer],{windowsHide:true,stdio:['pipe','pipe','pipe']});
  let stdout='';let stderr='';let completed=false;
  const finish=(error,result)=>{if(completed)return;completed=true;clearTimeout(timeout);if(error)reject(error);else resolve(result);};
  const timeout=setTimeout(()=>{child.kill();finish(Error('Installed SVG renderer timed out'));},30000);
  child.stdout.on('data',chunk=>{stdout+=chunk.toString();if(stdout.length>16*1024*1024){child.kill();finish(Error('Renderer output exceeded limit'));}});
  child.stderr.on('data',chunk=>{stderr=(stderr+chunk.toString()).slice(-16384);});
  child.on('error',error=>finish(error));child.stdin.on('error',error=>finish(error));
  child.on('close',code=>{
   if(code!==0){finish(Error(`Installed SVG renderer failed (${code}): ${stderr}`));return;}
   try{finish(undefined,JSON.parse(stdout));}catch(error){finish(Error(`Invalid renderer output: ${error.message}`));}
  });
  child.stdin.end(JSON.stringify(request));
 });
 const version=await invoke({action:'version'});
 const renderer={
  version,stop:async()=>{},
  renderPng:async(svg,size)=>Buffer.from((await invoke({action:'render',svg,size})).png,'base64'),
  contactSheet:async(assets,sources)=>{
   const pictures=assets.filter(asset=>asset.size<=256).map(asset=>({label:asset.path,size:asset.size,dark:asset.usage==='dark-background-tray',png:asset.bytes.toString('base64')}));
   const vectorSources=Object.fromEntries(['light','dark','small','monochrome'].map(name=>[name,sources[name].text.replaceAll('currentColor','#12343b')]));
   const result=await invoke({action:'sheet',pictures,sources:vectorSources});renderer.contactSheetFont=result.font;
   return Buffer.from(result.png,'base64');
  },
 };
 return renderer;
}

async function main(){
 const options=argumentsFrom(process.argv.slice(2));
 const outputDirectory=options['--output-dir'];const metadataPath=options['--metadata'];const contactSheetPath=options['--contact-sheet'];
 await assertPlainPath(manifestPath);const manifest=JSON.parse(await readFile(manifestPath,'utf8'));const jobs=exportJobs(manifest);
 for(const target of [metadataPath,contactSheetPath])assert.ok(!jobs.some(job=>path.join(outputDirectory,job.path)===target)&&path.join(outputDirectory,manifest.exports.windowsIcon.path)!==target,'Evidence path collides with an asset');
 const sources={};
 for(const name of ['light','dark','monochrome','small']){
  const filename=manifest.sources[name];assert.match(filename,/^icon-[a-z]+\.svg$/,'Invalid source filename');
  const sourcePath=path.join(sourceDirectory,filename);await assertPlainPath(sourcePath);const bytes=await readFile(sourcePath);const text=bytes.toString('utf8');
  assert.match(text,/<svg\b/,'Invalid SVG source');
  assert.ok(!/<(?:script|image|foreignObject|style)\b|\b(?:href|on\w+)\s*=|url\s*\(/i.test(text),'Brand SVG must be self-contained artwork');
  sources[name]={path:`docs/assets/chipdeck/${filename}`,sha256:hash(bytes),bytes:bytes.length,text};
 }
 const candidates=options['--browser']?[options['--browser']]:[
  'C:/Program Files/Google/Chrome/Application/chrome.exe','C:/Program Files (x86)/Google/Chrome/Application/chrome.exe',
  process.env.LOCALAPPDATA?path.join(process.env.LOCALAPPDATA,'Google/Chrome/Application/chrome.exe'):'',
  'C:/Program Files (x86)/Microsoft/Edge/Application/msedge.exe','C:/Program Files/Microsoft/Edge/Application/msedge.exe',
 ].filter(Boolean);
 const executable=options['--python']??candidates.find(candidate=>existsSync(candidate));if(!executable)throw Error('Chrome/Edge not found; pass --browser or --python with an installed renderer');
 await reserveDestination(outputDirectory,metadataPath,contactSheetPath);
 const renderer=options['--python']?await openPythonRenderer(executable):await openRenderer(executable);
 try{
  const assets=[];
  for(const job of jobs){
   let svg=sources[job.source].text;if(job.foreground)svg=svg.replaceAll('currentColor',job.foreground);
   const bytes=await renderPng(renderer,svg,job.size);const inspection=inspectPng(bytes,job.size);
   await assertPlainPath(outputDirectory);await writeFile(path.join(outputDirectory,job.path),bytes,{flag:'wx'});
   assets.push({...job,bytes,sha256:hash(bytes),inspection});
  }
  const frames=manifest.exports.windowsIcon.sizes.map(size=>({size,bytes:assets.find(asset=>asset.usage==='application'&&asset.size===size).bytes}));
  const ico=createIco(frames);const icoFrames=inspectIco(ico,frames);
  const icoPath=path.join(outputDirectory,manifest.exports.windowsIcon.path);await assertPlainPath(icoPath);await writeFile(icoPath,ico,{flag:'wx'});
  // Read the written bytes again; verification is of delivered files, not just buffers.
  for(const asset of assets){const actual=await readFile(path.join(outputDirectory,asset.path));assert.equal(hash(actual),asset.sha256);inspectPng(actual,asset.size);}
  inspectIco(await readFile(icoPath),frames);
  const sheet=await contactSheet(renderer,assets,sources);const sheetInspection=inspectPng(sheet,undefined,{requireTransparency:false});
  await assertPlainPath(contactSheetPath);await writeFile(contactSheetPath,sheet,{flag:'wx'});
  const metadata={
   schemaVersion:1,status:'exported-assets-verified',scope:'Original vector exports only; application, installer, taskbar and tray integration remain unverified.',
   productName:manifest.productName,sourceStatus:manifest.sourceStatus,sourceLicense:{spdx:'Apache-2.0',license:'LICENSE',notice:'NOTICE',thirdPartyArt:false},
   renderer:{engine:options['--python']?'MuPDF SVG rasterizer':'Chromium Canvas2D',executable,version:renderer.version,colorSpace:'srgb',headless:true,networkDuringRendering:options['--python']?'self-contained SVG strings only':'offline',nodeVersion:process.version},
   sources:Object.fromEntries(Object.entries(sources).map(([name,{text,...source}])=>[name,source])),
   assets:assets.map(({bytes,...asset})=>({...asset,bytes:bytes.length})),
   windowsIcon:{path:manifest.exports.windowsIcon.path,bytes:ico.length,sha256:hash(ico),encoding:'PNG frames / 32-bit RGBA',frames:icoFrames},
   contactSheet:{path:contactSheetPath,sha256:hash(sheet),bytes:sheet.length,font:renderer.contactSheetFont,...sheetInspection},
   outputDirectory,profile:renderer.profile,
   reproducibility:'Asset bytes require comparison across independent runs with the recorded renderer; cross-version reproducibility is not claimed.',
  };
  await assertPlainPath(metadataPath);await writeFile(metadataPath,`${JSON.stringify(metadata,null,2)}\n`,{flag:'wx'});
  console.log(`PASS ${assets.length} PNG assets, ${frames.length} ICO frames, transparent RGBA edges and contact sheet verified.\nMetadata: ${metadataPath}`);
 }finally{await renderer.stop();}
}

main().catch(error=>{console.error(error.message);process.exitCode=1;});
