// Offline check of 26.1209: real module factories, real picker header and selection callback.
const assert = require('node:assert/strict');
const crypto = require('node:crypto');
const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');
const dir = path.resolve(process.argv[2]);
const read = name => fs.readFileSync(path.join(dir, name), 'utf8');
const profiles = require('../src/CodexAccountManager/NativeFastContracts/26.1209.json');
const hash = text => crypto.createHash('sha256').update(text).digest('hex').toUpperCase();
const factory = src => vm.runInNewContext(src.replaceAll('export const ', 'var ') + '\n;__webpack_modules__;', {}, {timeout: 4000});
const exportModule = (exports, getters, values) => {
  for (const [key,get] of Object.entries(getters)) Object.defineProperty(exports, key, {get});
  Object.assign(exports,values);
};
function load(fn, deps) {
  const result = {};
  fn({}, result, Object.assign(id => {
    assert.ok(Object.hasOwn(deps, id), 'Unknown dependency ' + id);
    return deps[id];
  }, {d: exportModule}));
  return result;
}
const helpers = load(factory(read('186717.f64aa26a00.js')).eWgO, {});
const tiers = load(factory(read('448563.6989a96064.js')).l2g8, {eWgO:helpers,H5Qk:{YK: v=>v}});
const headerSource = read('491653.440caa1080.js');
const begin = headerSource.indexOf('function eT(e){let t,n,r,s,u,f,p');
const end = headerSource.indexOf('function eZ(e)',begin);
assert.ok(begin>0 && end>begin);
const jsx=(type, props)=>({type,props});
const memo={c:n=>Array(n).fill(Symbol('unset'))};
const render = vm.runInNewContext(headerSource.slice(begin,end)+';eT;', {
  i:memo, h:{A:()=>({formatMessage:msg=>msg.defaultMessage})}, b:{$:()=>({})}, a:{useId:()=> 'id'},
  l:{jsx,jsxs:jsx}, o:{A:'Formatted'}, eP:tiers, d:{gti:'fast-on',h2I:'fast-off'}, ey:{A:{}},
  c:{ms:{Item:'menuitem'}}, m:{I:'Layer'}, eA:{P:'Label'}, A:{N:'Animation'}, eS:{A:'Ultra'}
});
function getToggle(element) {
  if (!element) return;
  if (Array.isArray(element)) return element.map(getToggle).find(Boolean);
  if (element.props?.role==='menuitemcheckbox') return element.props;
  return getToggle(element.props?.children);
}
function checkHeader(options, selected, effort, expectButton=true) {
  let clicked;
  const tree=render({selectedPowerSelection:{model:'gpt-6.3-astra',reasoningEffort:effort},
    serviceTierOptions:options, selectedServiceTier:selected, onSelectServiceTier:id=>{clicked=id;},
    active:true,shouldReduceMotion:true,isExplicitModelSelection:true,modelSelectionDisabled:false});
  const toggle=getToggle(tree);
  assert.equal(tree.props['data-has-speed-control'],expectButton);
  assert.equal(Boolean(toggle),expectButton);
  if(!expectButton)return;
  assert.equal(toggle['aria-checked'],selected==='priority');
  toggle.onSelect({preventDefault(){}});
  assert.equal(clicked,selected==='priority'?null:'priority');
  return clicked;
}
for (const profile of profiles) {
  let s = read(path.basename(profile.url));
  assert.equal(hash(s),profile.sourceSha256);
  const original = factory(s);
  for(const p of profile.patches) {
    assert.equal(s.split(p.original).length,2);
    s=s.replace(p.original,()=>p.patched);
  }
  assert.equal(hash(s),profile.patchedSha256);
  const mod=factory(s);
  if(profile.patches[0].name==='current-model-options') {
    const decide=vm.runInNewContext('(th,tb,ty,nR,eP,h)=>{const '+profile.patches[0].patched+
      ';return t1?camTiers:[];}');
    const model={model:'gpt-6.3-astra',serviceTiers:[{id:'priority',name:'Fast'}]};
    const standard=tiers.HN(null), complete=tiers.HN(model);
    const choose=(availableOptions,access,locked=false,current=model)=>
      decide({availableOptions},current,access,locked,tiers,helpers);
    const options=choose(standard,{fast:true});
    assert.equal(options.length,2);
    assert.equal(choose(complete,{fast:true}),complete);
    assert.equal(choose(standard,null).length,0);
    assert.equal(choose(standard,{fast:false}).length,0);
    assert.equal(choose(standard,{fast:true},true).length,0);
    assert.equal(choose(standard,{fast:true},false,{model:'standard-only'}).length,0);
    for(const effort of ['low','persistent']){
      assert.equal(checkHeader(options,null,effort),'priority');
      assert.equal(checkHeader(options,'priority',effort),null);
    }
    continue;
  }
  let auth, query;
  const deps = {niyd:memo,fo2r:{Ul:()=> 'local',_U:()=>query}, Biv6:{Dc:{}},h6fL:{tn:()=>auth}, B81s:{b9:{}}, eWgO:helpers};
  const hook = load(mod.ipV4,deps).U;
  const previous = load(original.ipV4,deps).U;
  for(const authMethod of ['apikey','chatgpt','personalAccessToken','amazonBedrock','other']) {
    auth={authMethod,isLoading:false};
    query={data:undefined,isPending:true};
    assert.equal(hook({}).serviceTierAccess,null);
    query={data:{requirements:{featureRequirements:{fast_mode:false}}},isPending:false};
    assert.equal(hook({}).serviceTierAccess?.fast??false,false);
    query={data:{requirements:null},isPending:false};
    const access=hook({}).serviceTierAccess;
    if(authMethod==='apikey'){
      assert.equal(previous({}).serviceTierAccess,null);
      assert.equal(access.fast,true);
      assert.equal(access.ultrafast,false);
    } else assert.equal(JSON.stringify(access),JSON.stringify(previous({}).serviceTierAccess));
    if(!['apikey','chatgpt'].includes(authMethod))continue;
    for (const p of profile.patches.slice(1)) {
      const normalize = vm.runInNewContext(p.patched.slice(0,-p.original.length-2));
      const basic={model:'gpt-basic',serviceTiers:[],additionalSpeedTiers:[]};
      assert.equal(normalize(basic),basic);
      const native={model:'gpt-6.3-astra',serviceTiers:[{id:'priority',name:'Fast'}],additionalSpeedTiers:['fast']};
      assert.equal(normalize(native),native);
      const partial={...native,serviceTiers:[]};
      assert.equal(tiers.HN(partial).length,1);
      const model=normalize(partial);
      assert.equal(partial.serviceTiers.length,0);
      assert.equal(normalize(model),model);
      const options=tiers.HN(model).filter(row=>helpers.uw(row.value,access));
      assert.equal(options.length,2);
      for(const effort of ['low','persistent']) {
        const click=checkHeader(options,null,effort);
        assert.equal(tiers.DS(model,click),'priority');
        assert.equal(tiers.E_(model,click,access),'priority');
        assert.equal(tiers.E_(model,tiers.Q7(checkHeader(options,click,effort)),access),null);
        checkHeader(options.filter(row=>helpers.uw(row.value,{fast:false})),null,effort,false);
      }
    }
  }
}
console.log('PASS: '+profiles.length+' native chunks, combined and API logins, disabled policy, Fast on/off, low and persistent.');
