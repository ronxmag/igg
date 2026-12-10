// Mail page: static/modules/mail.js draws the overview, the letter list and the top senders, opens a letter, and sends
// the expected bodies for search, delete and a GM letter; a database without the table shows the reason only.
// Fake DOM; layout not tested. Run: node editor/tests/test_mail_ui.cjs
const fs=require('fs'),vm=require('vm'),path=require('path'),assert=require('node:assert/strict');
let component,calls=[],confirms=[];
const h=(tag,props,...kids)=>Object.assign({tag,value:'',checked:false,children:kids.flat(Infinity).filter(x=>x!=null),classList:{add(){}},append(...x){this.children.push(...x.flat(Infinity).filter(y=>y!=null));return this;},addEventListener(ev,fn){this['on'+ev]=fn;}},props||{});
const GW={h,module:(n,p)=>component=p,clear:n=>{n.children=[];return n;},confirm:async o=>{confirms.push(o);return true;},status(){},writeDone(){},writeError:async e=>{throw e;},on:()=>null};
vm.runInNewContext(fs.readFileSync(path.join(__dirname,'../static/modules/mail.js'),'utf8'),{window:{GW},console});
const walk=(x,out=[])=>{if(x&&typeof x==='object'){out.push(x);(x.children||[]).forEach(c=>walk(c,out));}return out;};
const text=x=>walk(x).flatMap(n=>(n.children||[]).filter(c=>typeof c==='string')).join(' ');
const letter={id:23,created:'2026-12-05 14:53',sender_name:'GM',sender_id:null,recipient:'Bob',recipient_id:2,kind:'gm',subject:'Welcome',read_at:null,deleted_at:null,deleted_by:null,shown:true,days_left:30};
const overview={ready:true,writable:true,reason:null,switch:true,note:'Players are not told straight away.',counts:{shown:1,week:2,all:3},
  limits:{subject:40,body:400,sender:32,keep_years:100,mailbox:50,page:50,top_days:7},top:[{sender_name:'Ann',kind:'player',letters:12,recipients:9}]};
const byText=(root,s)=>walk(root).find(n=>n.tag==='button'&&(n.children||[]).some(c=>typeof c==='string'&&c.startsWith(s)));
(async()=>{
  const el=h('div');
  const ctx={api:async(route,body)=>{calls.push({route,body});
    if(route==='overview')return overview;
    if(route.startsWith('search?'))return {total:1,page:1,size:50,rows:[letter]};
    if(route==='letter/23')return Object.assign({},letter,{body:'Line one',expires:'2027-01-04 14:53',read:null,deleted:null});
    if(route==='send')return {ok:true,recipient:{id:2,name:'Bob'},sent:{subject:body.subject,sender_name:body.sender_name||'GM'},inbox:3,full:false,note:'Players are not told straight away.'};
    return {ok:true};}};
  await component.mount.call(component,el,ctx);
  const t=text(el);
  assert.ok(t.includes('Welcome')&&t.includes('Bob')&&t.includes('GM'),'letter row');
  assert.ok(t.includes('Top senders in the last 7 days')&&t.includes('Ann')&&t.includes('12'),'top senders');
  assert.ok(walk(el).some(n=>n.tag==='a'&&n.href==='#/rates'),'link to Server rates');
  assert.ok(walk(el).some(n=>n.tag==='a'&&n.href==='#/character/2'),'recipient links to the character page');
  assert.equal(calls[1].route,'search?name=&who=any&all=0&page=1');
  // Search by recipient, including deleted.
  const all=walk(el);
  all.find(n=>n['aria-label']==='Name').value='Bob';
  all.find(n=>n['aria-label']==='Search in').value='to';
  all.find(n=>n['aria-label']==='Include deleted and expired letters').checked=true;
  await byText(el,'Search').onclick();
  assert.equal(calls.at(-1).route,'search?name=Bob&who=to&all=1&page=1');
  // Open the letter and delete it (asks first).
  await walk(el).find(n=>n['aria-label']==='Open letter 23').onclick();
  assert.ok(text(el).includes('Line one'),'letter body shown');
  await byText(el,'Delete letter').onclick();
  assert.equal(confirms.length,1);
  assert.ok(calls.some(c=>c.route==='letter/23/delete'),'delete posted');
  // Send a GM letter.
  const f=walk(el);
  f.find(n=>n['aria-label']==='To').value='bob';
  f.find(n=>n['aria-label']==='Subject').value='Hello';
  f.find(n=>n['aria-label']==='Text').value='Welcome back';
  await byText(el,'Send letter').onclick();
  assert.equal(JSON.stringify(calls.find(c=>c.route==='send').body),JSON.stringify({to:'bob',sender_name:'GM',subject:'Hello',body:'Welcome back'}));
  assert.ok(text(el).includes('Sent to'),'send result');
  // Older database: only the reason, no list and no send form.
  const el2=h('div');calls=[];
  await component.mount.call(component,el2,{api:async r=>{calls.push({route:r});return {ready:false,writable:false,reason:'This database has no letters table yet.',limits:overview.limits,note:''};}});
  assert.ok(text(el2).includes('no letters table yet'));
  assert.equal(calls.length,1,'no search on a database without the table');
  assert.ok(!byText(el2,'Send letter'),'no send button');
  // Switch off: the send form says nobody can read it yet.
  const el3=h('div');
  await component.mount.call(component,el3,{api:async r=>r==='overview'?Object.assign({},overview,{switch:false}):{total:0,page:1,size:50,rows:[]}});
  assert.ok(text(el3).includes('Player letters: off')&&text(el3).includes('nobody can read this'),'switch-off warning');
  assert.ok(!text(el).includes('nobody can read this'),'no warning while on');
  // Step C: silver and items per letter, read-only, with their state.
  const el4=h('div');
  const parcel=Object.assign({},letter,{id:31,kind:'player',silver:1000,post:{items:2,silver_rows:1,waiting:1,collected:2,closed:0,returned:0},post_state:'part collected'});
  await component.mount.call(component,el4,{api:async r=>r==='overview'?overview:r.startsWith('search?')?{total:1,page:1,size:50,parcels:true,rows:[parcel]}:
    Object.assign({},parcel,{body:'A sword',parcels:true,returned:null,attachments:[{kind:'silver',what:'1,000 Silver',state:'collected by Bob, 2026-12-05 15:00'},
      {kind:'mail_item',what:'Bronze Sword',state:'waiting in Bob\'s Prize Chest (item in the post)'}]})});
  assert.ok(walk(el4).some(n=>n.tag==='th'&&n.children[0]==='In the post'),'list has the post column');
  assert.ok(text(el4).includes('1,000 Silver')&&text(el4).includes('part collected'),'list shows silver and state');
  await walk(el4).find(n=>n['aria-label']==='Open letter 31').onclick();
  const t4=text(el4);
  assert.ok(t4.includes('Silver sent: 1,000 Silver')&&t4.includes('Bronze Sword')&&t4.includes('item in the post')&&t4.includes('collected by Bob'),'letter shows what it carried');
  assert.ok(!walk(el4).some(n=>n.tag==='button'&&String(n.children[0]||'').match(/collect|return/i)),'read-only: no buttons for attachments');
  assert.ok(!walk(el).some(n=>n.tag==='th'&&n.children[0]==='In the post'),'no post column before step C');
  console.log('PASS mail UI: list, top senders, rates link, search body, open + delete with confirm, GM letter body, missing-table message, switch-off warning, attachments (silver, items, state) read-only. Layout not tested.');
})().catch(e=>{console.error(e);process.exitCode=1;});
