// IG2: static/modules/system_alerts.js renders every alert from the catalogue and sends the expected bodies (fake DOM;
// layout not tested). Opening the page sends nothing but the overview read.
const fs=require('fs'),vm=require('vm'),path=require('path'),assert=require('node:assert/strict');
let component,calls=[],apiCalls=[];
const h=(tag,props,...kids)=>Object.assign({tag,value:'',checked:false,children:kids.flat(Infinity).filter(x=>x!=null&&x!==false),classList:{add(){}},append(...x){this.children.push(...x.flat(Infinity).filter(y=>y!=null&&y!==false));return this;},addEventListener(ev,fn){this['on'+ev]=fn;}},props||{});
const GW={h,module:(n,p)=>component=p,clear:n=>{n.children=[];return n;},confirm:async()=>true,status(){},writeDone(){},writeError:async e=>{throw e;},
  api:async(p,b)=>{apiCalls.push({p,b});return {ok:true};},pick:async()=>6521,catalog:{name:async()=>'Lv7 Skill Book Chest'}};
vm.runInNewContext(fs.readFileSync(path.join(__dirname,'../static/modules/system_alerts.js'),'utf8'),{window:{GW},console});
const catalog=JSON.parse(fs.readFileSync(path.join(__dirname,'../data/system_alerts_catalog.json'),'utf8'));
const overview={catalog,table:true,why_missing:null,version:'v1',writable:true,applies:'game_reload',
  rows:{marriage:{alert_id:'marriage',enabled:true,channels:'board',colour:null,template:null,filters:{},updated_at:'2026-11-25T10:00:00'}},
  switches:{'board.lottery_hints':{value:1,default:1,label:'Board: show lottery hints',description:'x'},'npc.lottery':{value:1,default:0,label:'Lottery',description:'y'}},
  server:{reachable:true,supported:true,revision:'abc',hooks_on:[],rows:1},item_names:{'4259':'Golden Gem','6520':'Lv6 Skill Book Chest'},
  kinds:['weapon','ring','consume item'],maps:[{id:5,name:'Nemea'},{id:3,name:'Parnitha'}]};
const plain=x=>JSON.parse(JSON.stringify(x));
const last=()=>calls.filter(c=>c.route!=='overview').at(-1);
const walk=(x,out=[])=>{if(x&&typeof x==='object'){out.push(x);(x.children||[]).forEach(c=>walk(c,out));}return out;};
const text=x=>walk(x).flatMap(n=>(n.children||[]).filter(c=>typeof c==='string')).join(' ');
const card=(el,title)=>walk(el).find(n=>n.class&&String(n.class).startsWith('gw-sa-card')&&text(n).includes(title));
const button=(node,label)=>walk(node).find(n=>n.tag==='button'&&(n.children||[]).some(c=>typeof c==='string'&&c.startsWith(label)));
const checkbox=(node,label)=>{const l=walk(node).find(n=>n.tag==='label'&&(n.children||[]).some(c=>typeof c==='string'&&c.includes(label)));return walk(l).find(n=>n.tag==='input');};
(async()=>{
  const el=h('div');const ctx={api:async(route,body)=>{calls.push({route,body});return route==='overview'?overview:{ok:true,reload:{ok:true}};}};
  await component.mount.call(component,el,ctx);
  assert.deepEqual(plain(calls.map(c=>c.route)),['overview'],'opening the page only reads');
  const t=text(el);
  for(const a of catalog.alerts) assert.ok(t.includes(a.title),'lists '+a.title);
  assert.ok(t.includes('As today')&&t.includes('Moved')&&t.includes('Always sent')&&t.includes('Other page'),'status pills');
  assert.ok(t.includes('New alerts you can switch on (all off now)'),'new alerts section');
  assert.ok(t.includes('No new alert is on')&&t.includes('within about 10 seconds'),'head counts new alert rows, about 10 seconds');
  assert.ok(text(card(el,'Rare monster drop')).includes('every pick-up of that kind is announced'),'hint on your own list');
  // Existing alert: switch the lottery hint off.
  let c=card(el,'Rags to Riches lottery hint');
  assert.ok(text(c).includes('Rags to Riches: 40 entries so far'),'example text');
  checkbox(c,'Send this alert').onchange({target:{checked:false}});
  await button(card(el,'Rags to Riches lottery hint'),'Save').onclick();
  assert.deepEqual(plain(last()),{route:'save',body:{alert_id:'lottery_hint',enabled:false,channels:null,colour:null,version:'v1'}});
  // Existing alert saved as today = no channels (today's code path).
  c=card(el,'Hera');
  const before=calls.length;
  await button(c,'Save').onclick();
  assert.equal(calls.length,before,'saving an unchanged alert sends nothing');
  assert.ok(text(card(el,'Hera')).includes('Chat box: only while'),'the chat sub-switch is named on the card');
  assert.ok(!t.includes('board.world_boss_chat_line'),'no raw switch keys in the text');
  // Move Hera to the board only.
  checkbox(card(el,'Hera'),'Pop-up (top middle)').onchange({target:{checked:false}});
  checkbox(card(el,'Hera'),'Chat box').onchange({target:{checked:false}});
  checkbox(card(el,'Hera'),'Board above chat').onchange({target:{checked:true}});
  await button(card(el,'Hera'),'Save').onclick();
  assert.deepEqual(plain(last().body),{alert_id:'hera_labyrinth',enabled:true,channels:['board'],colour:null,version:'v1'});
  // A changed alert offers Back to today.
  await button(card(el,'Wedding'),'Back to today').onclick();
  assert.deepEqual(plain(last()),{route:'reset',body:{alert_id:'marriage',version:'v1'}});
  // On/off-only: no channel boxes on the Troy card.
  assert.ok(!checkbox(card(el,'Trojan Expedition heroes'),'Board above chat'),'Troy is on/off only');
  // New alert: switch the Golden Gem on with its defaults.
  c=card(el,'Golden Gem found');
  assert.ok(text(c).includes('Golden Gem'),'preset item shown');
  checkbox(c,'Switch this alert on').onchange({target:{checked:true}});
  await button(card(el,'Golden Gem found'),'Save').onclick();
  assert.deepEqual(plain(last().body),{alert_id:'drop_golden_gem',enabled:true,channels:['board'],colour:null,template:null,filters:{},version:'v1'});
  // New alert with an item picked and a map filter.
  c=card(el,'Skill Book Chest found');
  await button(c,'Add item').onclick();
  const mapSel=walk(card(el,'Skill Book Chest found')).find(n=>n.tag==='select'&&n['aria-label']==='Add a map');
  mapSel.onchange({target:{value:'5'}});
  checkbox(card(el,'Skill Book Chest found'),'Switch this alert on').onchange({target:{checked:true}});
  await button(card(el,'Skill Book Chest found'),'Save').onclick();
  assert.deepEqual(plain(last().body.filters),{item_ids:[6521],maps:[5]});
  // Four attributes: the suggested 4 is filled in and can be cleared.
  const four=card(el,'Gear with 4 or more attributes found');
  assert.ok(text(four).includes('Usable items')&&!text(four).includes('consume item'),'plain kind names');
  checkbox(four,'Switch this alert on').onchange({target:{checked:true}});
  await button(card(el,'Gear with 4 or more attributes found'),'Save').onclick();
  assert.deepEqual(plain(last().body.filters),{min_attributes:4},'the suggestion is saved');
  // Existing switch: through the rates module.
  await button(card(el,'Rags to Riches lottery hint'),'On').onclick();
  assert.deepEqual(plain(apiCalls.at(-1)),{p:'/api/m/rates/save',b:{values:{'npc.lottery':0},expected:{'npc.lottery':1}}});
  // Flood guard.
  await button(walk(el).find(n=>n.tag==='section'&&text(n).includes('Flood guard')),'Save').onclick();
  assert.deepEqual(plain(last().body),{alert_id:'new_alert_limits',per_minute:6,repeat_seconds:60,version:'v1'});
  console.log('PASS system alerts UI: every alert listed, opening reads only, off / as-today / moved / back-to-today bodies, on/off-only Troy, new alerts with filters, switches via rates, flood guard. Layout not tested.');
})().catch(e=>{console.error(e);process.exitCode=1;});
