const {app,BrowserWindow,protocol}=require('electron');
const fs=require('fs'),path=require('path');
const run=process.argv[2];
const mode=process.argv[3];
const sources=process.argv[4];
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
      const {__webpack_modules__:m}=await import('app://-/assets/async/887074.1b23f2c72c.js');
      const deps={QosV:{c:n=>Array(n).fill(Symbol('empty'))},Q840:{Ul:()=> 'local',_U:()=>({data:undefined,isPending:true})},eWgO:{},tl5a:{Dc:{}},h6fL:{tn:()=>({authMethod:'apikey',isLoading:false})},B81s:{b9:{}}};
      const r=Object.assign(k=>deps[k],{d:(out,getters,values)=>{for(const [k,v]of Object.entries(values??{}))Object.defineProperty(out,k,{value:v});}});
      const out={};m.ipV4({},out,r);const access=out.U({hostId:'local'});globalThis.fixtureResult={fast:access.serviceTierAccess?.fast===true};
      document.body.textContent=JSON.stringify(fixtureResult);
      </script>`,{headers:{'Content-Type':'text/html'}});
    }
    const name=path.basename(url.pathname);
    if(name==='887074.1b23f2c72c.js')return new Response(fs.readFileSync(path.join(sources,name),'utf8')+(mode==='changed'?'\n//unknown revision':''),{headers:{'Content-Type':'text/javascript'}});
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
