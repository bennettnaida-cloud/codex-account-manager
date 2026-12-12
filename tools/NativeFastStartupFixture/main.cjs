const {app,BrowserWindow,protocol}=require('electron');
const fs=require('fs'),path=require('path');
const run=process.argv[2];
const mode=process.argv[3];
const sources=process.argv[4];
const current=fs.existsSync(path.join(sources,'160267.d92bbe942a.js'));
const chunk=current?'160267.d92bbe942a.js':'887074.1b23f2c72c.js';
const picker='440541.547c4916e6.js';
const combined=mode==='combined';
if(combined&&!current)throw new Error('Combined fixture requires the 26.1209 modules');
app.setPath('userData',path.join(run,'profile'));
app.commandLine.appendSwitch('remote-debugging-address','127.0.0.1');
app.commandLine.appendSwitch('remote-debugging-port','19366');
protocol.registerSchemesAsPrivileged([{scheme:'app',privileges:{standard:true,secure:true,supportFetchAPI:true}}]);
let loads=0,window;
app.whenReady().then(()=>{
  protocol.handle('app',request=>{
    const url=new URL(request.url);
    if(url.pathname==='/index.html'){
      loads++;
      fs.writeFileSync(path.join(run,'loads.txt'),String(loads));
      return new Response(`<!doctype html><meta charset="utf-8"><title>Isolated API Fast fixture</title><script type="module">
      const {__webpack_modules__:m}=await import('app://-/assets/async/${chunk}');
      const deps={QosV:{c:n=>Array(n).fill(Symbol('empty'))},Q840:{Ul:()=> 'local',_U:()=>({data:undefined,isPending:true})},eWgO:{},tl5a:{Dc:{}},h6fL:{tn:()=>({authMethod:'apikey',isLoading:false})},B81s:{b9:{}}};
      if (${current}) Object.assign(deps,{niyd:deps.QosV,Biv6:deps.tl5a,fo2r:{Ul:()=> 'local',_U:()=>({data:{requirements:null},isPending:false})},eWgO:{W6:()=>({fast:true,ultrafast:false})}});
      const r=Object.assign(k=>deps[k],{d:(out,getters,values)=>{for(const [k,v]of Object.entries(values??{}))Object.defineProperty(out,k,{value:v});}});
      if (${combined}) deps.h6fL.tn=()=>({authMethod:'chatgpt',isLoading:false});
      const out={};m.ipV4({},out,r);const access=out.U({hostId:'local'});globalThis.fixtureResult={fast:access.serviceTierAccess?.fast===true};
      if (${combined}) {
        const {__webpack_modules__:ui}=await import('app://-/assets/async/${picker}');
        const module=Object.values(ui).map(String).find(s=>s.includes('serviceTierOptions:t1?'));
        const decision=module?.match(/camTiers=.*?,t1=.*?(?=,t5=)/)?.[0];
        const select=decision&&Function('th','tb','ty','nR','eP','h','const '+decision+';return t1?camTiers:[]');
        const options=select?.({availableOptions:[{value:null}]},
          {model:'gpt-6.3-astra',serviceTiers:[{id:'priority',name:'Fast'}]},access.serviceTierAccess,false,
          {HN:model=>model.serviceTiers.map(t=>({value:t.id,iconKind:'fast'}))},{uw:(v,a)=>a.fast});
        fixtureResult.fast=options?.length===2&&options[1].value==='priority';
      }
      document.body.textContent=JSON.stringify(fixtureResult);
      </script>`,{headers:{'Content-Type':'text/html'}});
    }
    const name=path.basename(url.pathname);
    if(name===chunk||(combined&&name===picker))return new Response(fs.readFileSync(path.join(sources,name),'utf8')+(mode==='changed'?'\n//unknown revision':''),{headers:{'Content-Type':'text/javascript'}});
    return new Response('',{status:404});
  });
  const timer=setInterval(async()=>{
    if(fs.existsSync(path.join(run,'stop'))){clearInterval(timer);app.quit();return;}
    if(!window&&fs.existsSync(path.join(run,'start'))){
      window=new BrowserWindow({show:false,webPreferences:{contextIsolation:true,nodeIntegration:false}});
      await window.loadURL('app://-/index.html');
      for(let i=0;i<50;i++){
        const value=await window.webContents.executeJavaScript('globalThis.fixtureResult');
        if(value){fs.writeFileSync(path.join(run,'result.json'),JSON.stringify({...value,loads}));break;}
        await new Promise(r=>setTimeout(r,100));
      }
    }
  },50);
});
