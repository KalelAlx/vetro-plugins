'use strict';
const {test} = require('node:test');
const assert = require('node:assert/strict');
const fs = require('fs'), path = require('path');
const root = path.join(__dirname,'..');

test('WLED helper payload verification rejects source mismatch', () => {
    const {verifyPayload} = require('../scripts/build-wled-screen-sync-helper.cjs');
    const rebuilt = Buffer.from('Colour.dll fixture');
    assert.throws(() => verifyPayload(rebuilt, Buffer.from('different').toString('base64')), /SHA-256 mismatch/);
});

test('WLED source has no WLED Freqwave mode and uses runtime files', () => {
    const files = ['index.js','settings.js','Colour.cs','controls.json','panel.html'].map(name => fs.readFileSync(path.join(root,'plugins/wled-screen-sync',name),'utf8'));
    const joined = files.join('\n');
    assert(!/Freqwave|Lighting.?===?.?['"]audio|WLED audio sync/.test(joined));
    assert(!/\/tmp\/ambilight-studio-(rate|preview)/.test(joined));
    assert(joined.includes('runtimeDir'));
    assert(joined.includes('screen-audio'));
});

test('WLED helper has platform and 32-bit native guards', () => {
    const colour = fs.readFileSync(path.join(root,'plugins/wled-screen-sync/Colour.cs'),'utf8');
    const plane = fs.readFileSync(path.join(root,'plugins/wled-screen-sync/VideoPlaneCapture.cs'),'utf8');
    assert.match(colour,/--check-platform/);
    assert.match(colour,/IntPtr\.Size!=4/);
    assert.match(plane,/IntPtr\.Size != 4/);
});

const http = require('node:http');
const events = require('node:events');
const os = require('node:os');
const controller = require('../plugins/wled-screen-sync/controller');

test('controller deadlines, oversized bodies and interrupted responses complete once', async t => {
    const srv=http.createServer((req,res)=>{
        if(req.url==='/large')res.end(Buffer.alloc(65537));
        else if(req.url==='/partial'){res.write('part'); setImmediate(()=>res.destroy());}
    });
    await new Promise(resolve=>srv.listen(0,'127.0.0.1',resolve));
    t.after(()=>srv.close());
    for(const path of ['/large','/partial','/silent']){
        let calls=0;
        const error=await new Promise(resolve=>controller('127.0.0.1',path,150,null,e=>{
            calls++;resolve(e);
        },srv.address().port));
        assert(error instanceof Error);
        await new Promise(resolve=>setImmediate(resolve));
        assert.equal(calls,1);
    }
});

function harness(t, initial) {
    const dir=fs.mkdtempSync(path.join(os.tmpdir(),'studio-check-'));
    t.after(()=>fs.rmSync(dir,{recursive:true,force:true}));
    let data={...initial}, failRestore=false, rejectPowerOn, rejectInfo;
    const writes=[], commands=[], requests=[], power=new Map();
    t.mock.method(http,'request',(opts,onResponse)=>{
        const req=new events.EventEmitter();
        req.setTimeout=req.destroy=()=>{};
        req.end=body=>queueMicrotask(()=>{
            requests.push(opts);
            const res=new events.EventEmitter();
            res.statusCode=200;
            let result=opts.path==='/json/info'
                ? {brand:opts.host===rejectInfo?'Other':'WLED',ver:'0.15.0',leds:{count:538}}
                : {on:power.get(opts.host)||false,bri:60,seg:[{id:0,fx:77}]};
            if(body){
                const patch=JSON.parse(body); writes.push(patch);
                if(failRestore && patch.on===false)res.statusCode=503;
                const accepted=res.statusCode===200 && !(patch.on===true && opts.host===rejectPowerOn);
                if(accepted && typeof patch.on==='boolean')power.set(opts.host,patch.on);
                result={success:accepted};
            }
            onResponse(res);res.emit('data',Buffer.from(JSON.stringify(result)));res.emit('end');
        });
        return req;
    });
    return {ctx:{dir,config:{get:()=>structuredClone(data),set:v=>{data=structuredClone(v);}},
        execute:async cmd=>{commands.push(cmd);return {exit_code:0,stdout:cmd.includes('MainPID')?'stopped':'inactive'};}},
        writes,commands,requests,power,fail:v=>{failRestore=v;},
        rejectPowerOn:host=>{rejectPowerOn=host;},rejectInfo:host=>{rejectInfo=host;}};
}

test('power snapshot survives lost stop, retries failed restore, never writes segment edits',async t=>{
    const h=harness(t,{Wled:'192.168.2.1'}), create=require('../plugins/wled-screen-sync/settings');
    const instance=()=>create(h.ctx,()=>({}),()=>{});
    await instance().start();
    assert.deepEqual(h.ctx.config.get().savedWledStates,{'192.168.2.1':{on:false}});
    const restart=instance();await restart.start();
    h.fail(true);await assert.rejects(restart.stop(),/503/);
    assert.deepEqual(h.ctx.config.get().savedWledStates,{'192.168.2.1':{on:false}});
    h.fail(false);await restart.stop();
    assert.deepEqual(h.ctx.config.get().savedWledStates,{});
    assert.deepEqual(h.writes,[{on:true},{on:false},{on:false}]);
});

test('a launch acknowledgement does not reset the five-start crash budget',async t=>{
    const h=harness(t,{Wled:'192.168.2.1',Lighting:'tv-audio'});
    const timers=new Map();
    t.mock.method(global,'setInterval',(fn,ms)=>{timers.set(ms,fn);return ms;});
    t.mock.method(global,'clearInterval',ms=>timers.delete(ms));
    let now=50000;
    t.mock.method(Date,'now',()=>now);
    const shard=require('../plugins/wled-screen-sync')(h.ctx);
    await shard.start();
    for(let i=0;i<20;i++){now+=65000;await timers.get(5000)();timers.get(2000)();}
    assert.equal(h.commands.filter(cmd=>cmd.includes('systemd-run')).length,5);
    assert.equal(shard.status().state,'failed');
    assert(!h.commands.some(cmd=>cmd.startsWith('busctl') || cmd.startsWith('systemctl stop')));
    await shard.stop();
});

test('WLED validation failure keeps capture stopped and Start validates again before launch',async t=>{
    const address='192.168.2.1', h=harness(t,{Wled:address});
    h.rejectInfo(address);
    const shard=require('../plugins/wled-screen-sync')(h.ctx);
    t.after(()=>shard.stop());
    await shard.start();
    assert.equal(shard.status().state,'validation-backoff');
    assert.match(shard.status().stdout,/Retrying in 5 seconds/);
    assert(!h.commands.some(command=>command.includes('systemd-run')));
    assert(!fs.existsSync(path.join(h.ctx.dir,'runtime','capture-heartbeat')));

    let checks=h.requests.filter(request=>request.path==='/json/info').length;
    const refused=await routeCall(shard.route,'POST','capture-action',{action:'start'});
    assert.equal(refused.body.ok,false);
    assert(h.requests.filter(request=>request.path==='/json/info').length>checks);
    assert(!h.commands.some(command=>command.includes('systemd-run')));

    h.rejectInfo(null);
    checks=h.requests.filter(request=>request.path==='/json/info').length;
    const started=await routeCall(shard.route,'POST','capture-action',{action:'start'});
    assert.equal(started.body.ok,true);
    assert(h.requests.filter(request=>request.path==='/json/info').length>checks);
    assert(h.commands.some(command=>command.includes('systemd-run')));
});

test('cold boot validation retries with backoff before enabling capture',async t=>{
    const address='192.168.2.1', h=harness(t,{Wled:address});
    const timers=new Map();
    t.mock.method(global,'setInterval',(fn,ms)=>{timers.set(ms,fn);return ms;});
    t.mock.method(global,'clearInterval',ms=>timers.delete(ms));
    let now=50000;
    t.mock.method(Date,'now',()=>now);
    h.rejectInfo(address);
    const shard=require('../plugins/wled-screen-sync')(h.ctx);
    t.after(()=>shard.stop());
    await shard.start();
    const count=()=>h.requests.filter(request=>request.path==='/json/info').length;
    const initial=count();
    await timers.get(5000)();
    assert.equal(count(),initial);
    now+=5000;
    await timers.get(5000)();
    assert.equal(count(),initial+1);
    assert.match(shard.status().stdout,/Retrying in 10 seconds/);
    assert(!h.commands.some(command=>command.includes('systemd-run')));
    assert(!fs.existsSync(path.join(h.ctx.dir,'runtime','capture-heartbeat')));
    h.rejectInfo(null);
    now+=10000;
    await timers.get(5000)();
    assert.equal(count(),initial+2);
    assert(h.commands.some(command=>command.includes('systemd-run')));
});

test('loopback target does not start the helper or poll HDR',async t=>{
    const h=harness(t,{Wled:'127.0.0.1'});
    const shard=require('../plugins/wled-screen-sync')(h.ctx);
    await shard.start();await shard.stop();
    assert(!h.commands.some(cmd=>cmd.includes('systemd-run')||cmd.startsWith('busctl')));
    assert.equal(h.writes.length,0);
});

function routeCall(fn, method, sub, payload) {
    return new Promise(resolve => {
        const req = new events.EventEmitter();
        req.method = method;
        req.destroy = () => {};
        let code = 200, out = '';
        const res = {
            writeHead(c) { code = c; },
            end(data) { out = data ? data.toString() : ''; resolve({code, body: out ? JSON.parse(out) : null}); }
        };
        fn(req, res, sub);
        if (payload !== undefined) {
            req.emit('data', Buffer.from(typeof payload === 'string' ? payload : JSON.stringify(payload)));
            req.emit('end');
        }
    });
}

test('wled-probe and settings accept only private WLED targets and preserve explicit side counts', async t => {
    const h = harness(t, {Wled: '127.0.0.1'});
    const create = require('../plugins/wled-screen-sync/settings');
    const route = create(h.ctx, () => ({state: 'active'}), () => {});
    for (const bad of ['127.0.0.1', '0.0.0.0', '169.254.1.1', '224.0.0.1', '255.255.255.255', '192.0.2.1', '172.32.0.1', '192.168.1.01']) {
        const res = await routeCall(route, 'POST', 'wled-probe', {address: bad});
        assert.equal(res.code, 400);
    }
    const badSetting = await routeCall(route, 'POST', 'settings', {Wled: '192.0.2.1'});
    assert.equal(badSetting.code, 400);
    assert.equal(h.requests.length, 0);
    h.rejectInfo('10.0.0.1');
    assert.equal((await routeCall(route, 'POST', 'settings', {Wled: '10.0.0.1'})).code, 400);
    assert.equal((await routeCall(route, 'POST', 'wled-probe', {address: '10.0.0.1'})).code, 400);
    assert(h.requests.every(request=>request.path==='/json/info'));
    assert.equal(h.writes.length, 0);
    const custom = await routeCall(route, 'POST', 'settings', {
        Wled: '192.168.2.50', TopCount: 50, RightCount: 10, BottomCount: 0, LeftCount: 10
    });
    assert.equal(custom.code, 200);
    assert.equal(custom.body.values.TopCount, 50);
    assert.equal(custom.body.values.BottomCount, 0);
    assert.equal(custom.body.values.Leds, 70);
});

test('unreachable prior WLED controller does not lock out target switching and stale preview is cleared', async t => {
    const h = harness(t, {Wled: '192.168.2.1', savedWledStates: {'192.168.2.1': {on: false}}});
    h.fail(true);
    const create = require('../plugins/wled-screen-sync/settings');
    let liveState = {state: 'stopped'};
    const route = create(h.ctx, () => liveState, () => {});
    const sw = await routeCall(route, 'POST', 'settings', {Wled: '127.0.0.1'});
    assert.equal(sw.code, 200);
    assert.equal(h.ctx.config.get().Wled, '127.0.0.1');
    assert.deepEqual(h.ctx.config.get().savedWledStates, {'192.168.2.1': {on: false}});

    fs.mkdirSync(path.join(h.ctx.dir, 'runtime'), {recursive: true});
    const previewPath = path.join(h.ctx.dir, 'runtime', 'preview.b64');
    fs.writeFileSync(previewPath, Buffer.alloc(144, 0xaa).toString('base64'));
    const stoppedPrev = await routeCall(route, 'GET', 'preview');
    assert.equal(stoppedPrev.body.rgb, '');
    liveState = {state: 'active'};
    const rgb=Buffer.alloc(144,0xaa).toString('base64');
    fs.writeFileSync(previewPath,rgb+'\n8,92,255');
    assert.deepEqual((await routeCall(route,'GET','preview')).body,{rgb,bands:[8,92,255]});
    fs.writeFileSync(previewPath,'\n0,0,25');
    assert.deepEqual((await routeCall(route,'GET','preview')).body,{rgb:'',bands:[0,0,25]});
    fs.writeFileSync(previewPath,rgb+'\n999,0,25');
    assert.equal((await routeCall(route,'GET','preview')).body.bands,null);
    const oldTime = new Date(Date.now() - 10000);
    fs.utimesSync(previewPath, oldTime, oldTime);
    const stalePrev = await routeCall(route, 'GET', 'preview');
    assert.equal(stalePrev.body.rgb, '');
});

test('brightness changes never write controller state', async t => {
    const address='192.168.2.1';
    const h=harness(t,{Wled:address});
    h.power.set(address,true);
    const route=require('../plugins/wled-screen-sync/settings')(h.ctx,()=>({}));
    await route.start();
    const result=await routeCall(route,'POST','settings',{Brightness:40});
    assert.equal(result.code,200);
    assert.equal(h.ctx.config.get().Brightness,40);
    await route.stop();
    assert.deepEqual(h.writes,[]);
});

test('a rejected replacement leaves the original powered on and keeps its snapshot', async t => {
    const previous='192.168.2.1', next='192.168.2.2';
    const h=harness(t,{Wled:previous});
    h.rejectPowerOn(next);
    const route=require('../plugins/wled-screen-sync/settings')(h.ctx,()=>({}));
    await route.start();
    const result=await routeCall(route,'POST','settings',{Wled:next});
    assert.equal(result.code,400);
    assert.equal(h.ctx.config.get().Wled,previous);
    assert.equal(h.power.get(previous),true);
    assert.equal(h.power.get(next),false);
    assert.deepEqual(h.ctx.config.get().savedWledStates,{[previous]:{on:false}});
});

test('capture stop and restart failures revoke the heartbeat and report failure', async t => {
    const h=harness(t,{Wled:'192.168.2.1',Lighting:'tv-audio'});
    let timedOut=false,blocked=false;
    h.ctx.execute=async cmd=>{
        h.commands.push(cmd);
        if(cmd.includes('MainPID'))return {exit_code:blocked?1:0,timed_out:timedOut,stdout:blocked?'':'stopped'};
        return {exit_code:0,stdout:'active'};
    };
    const shard=require('../plugins/wled-screen-sync')(h.ctx);
    t.after(()=>shard.stop());
    await shard.start();
    const heartbeat=path.join(h.ctx.dir,'runtime','capture-heartbeat');
    assert(fs.existsSync(heartbeat));
    blocked=true;
    const restart=await routeCall(shard.route,'POST','capture-action',{action:'restart'});
    assert.equal(restart.code,500);
    assert.equal(shard.status().state,'stop-failed');
    assert(!fs.existsSync(heartbeat));
    assert(!h.commands.some(command=>command.includes('systemd-run')));
    assert.equal((await routeCall(shard.route,'POST','capture-action',{action:'start'})).code,500);
    assert(!fs.existsSync(heartbeat));
    blocked=false;
    assert.equal((await routeCall(shard.route,'POST','capture-action',{action:'start'})).body.ok,true);
    assert(fs.existsSync(heartbeat));
    timedOut=true;
    const stop=await routeCall(shard.route,'POST','capture-action',{action:'stop'});
    assert.equal(stop.code,500);
    assert.match(stop.body.error,/timed out/);
    assert(!fs.existsSync(heartbeat));
});

test('picture settings and redundant Start keep the existing capture owner',async t=>{
    const h=harness(t,{Wled:'192.168.2.1',Lighting:'screen'});
    const shard=require('../plugins/wled-screen-sync')(h.ctx);
    t.after(()=>shard.stop());
    await shard.start();
    const count=h.commands.length;
    for(const patch of [{Smooth:12},{Source:'sampler'},{Source:'hybrid'},{SamplerSpeed:'adaptive'}]){
        assert.equal((await routeCall(shard.route,'POST','settings',patch)).code,200);
    }
    await routeCall(shard.route,'POST','capture-action',{action:'start'});
    assert.equal(h.commands.length,count);
    assert(!h.commands.some(c=>c.includes('systemctl stop')));
});

test('Ambilight MQTT discovery, command filtering, reconnect and cleanup',async t=>{
    const clients=[],actions=[],cfg={enabled:true,host:'broker',clientId:'tv1',topicPrefix:'living',password:'example',tls:true};
    let refresh;
    t.mock.method(global,'setInterval',fn=>{refresh=fn;return 1;});
    t.mock.method(global,'clearInterval',()=>{});
    class Client extends events.EventEmitter {
        constructor(opts){super();clients.push(this);this.opts=opts;this.sent=[];}
        connect(){this.emit('connect');}
        subscribe(topic){this.topic=topic;this.emit('subscribed',{topic,accepted:true});}
        publish(topic,value,opts){this.sent.push({topic,value,opts});}
        close(){this.closed=true;}
    }
    const bridge=require('../plugins/wled-screen-sync/ha-buttons')(a=>{actions.push(a);return {ok:true};},()=>({read:()=>cfg,Client}));
    const msg=(c,a,opts)=>c.emit('message',{topic:c.topic,payload:Buffer.from(a),...opts});
    bridge.enable(true);
    const c=clients[0];
    assert.notEqual(c.opts.clientId,cfg.clientId);
    assert.equal(c.opts.tls,true);
    assert.equal(c.topic,'living/tv1/ambilight/set');
    assert.deepEqual(c.sent.slice(0,3).map(x=>JSON.parse(x.value).payload_press),['start','stop','restart']);
    assert(c.sent.every(x=>x.opts.retain));
    assert(!JSON.stringify(c.sent).includes(cfg.password));
    msg(c,'stop',{retained:true});msg(c,'start',{duplicate:true});msg(c,'restart',{topic:'other'});msg(c,'unsupported');
    assert.deepEqual(actions,[]);
    let now=100000;
    t.mock.method(Date,'now',()=>now);
    for(const a of ['stop','start','restart']){
        msg(c,a);msg(c,a);
        await new Promise(resolve=>setImmediate(resolve));now+=1000;
    }
    assert.deepEqual(actions,['stop','start','restart']);
    c.emit('close');refresh();
    assert.equal(clients.length,2);
    msg(c,'stop');
    bridge.stop();
    const next=clients[1];
    assert(next.closed && next.sent.slice(-3).every(x=>x.value===''));
    msg(next,'start');
    await new Promise(resolve=>setImmediate(resolve));
    assert.equal(actions.length,3);
});

test('settings show only the applicable picture, smoothing and audio controls', () => {
    const fields = require('../plugins/wled-screen-sync/controls.json');
    const html = fs.readFileSync(path.join(root,'plugins/wled-screen-sync/panel.html'),'utf8');
    const applies = require('node:vm').runInNewContext('('+html.slice(html.indexOf('function applies('),html.indexOf('function setView('))+')');
    const values = Object.fromEntries(fields.map(f=>[f.key,f.default]));
    for(const Lighting of ['screen','screen-audio','tv-audio']){
        for(const Source of ['auto','hybrid','sampler']){
            for(const Blend of [0,60]){
                for(const AudioSampling of ['custom','balanced','impact','music']){
                    const mode={...values,Lighting,Source,Blend,AudioSampling};
                    const shown=fields.filter(f=>applies(f,mode)).map(f=>f.key);
                    assert.equal(shown.includes('Smooth'),Lighting!=='tv-audio');
                    assert.equal(shown.includes('Glow'),Lighting!=='tv-audio');
                    assert.equal(shown.includes('ZonesMode'),Lighting!=='tv-audio'&&Source!=='sampler');
                    assert.equal(shown.filter(k=>/Effect$|Reaction$/.test(k)).length,Lighting==='screen'?0:1);
                }
            }
        }
    }
    assert.deepEqual(fields.filter(f=>f.group==='TV audio'&&applies(f,{...values,Lighting:'screen-audio',AudioBlend:0})).map(f=>f.key),['AudioBlend']);
});

for(const [label,old,expected] of [
    ['Zen',{Zen:true,ZenBlend:62,ZenFloor:15,ZenFade:950},[62,15,950,16]],
    ['whole strip',{Zen:false,ZenBlend:60,SampleMode:'whole'},[100,0,125,16]],
    ['median',{SampleMode:'median'},[0,0,125,16]],
    ['edge weighted',{SampleMode:'weighted'},[0,0,125,16]],
    ['outer edge',{SampleMode:'edge'},[0,0,125,0]]
])test('migrates '+label+' without changing controller settings',async t=>{
    const h=harness(t,{...old,HaButtons:true,Brightness:80,CaptureHz:30,CaptureResolution:'640x360'});
    const route=require('../plugins/wled-screen-sync/settings')(h.ctx,()=>({}));
    await route.start();
    const v=h.ctx.config.get();
    assert.deepEqual([v.Blend,v.Glow,v.Smooth,v.Depth],expected);
    assert.equal(v.HaButtons,true);
    assert.equal(v.Brightness,80);
    assert.equal(v.SampleMode,'average');
    for(const k of ['Zen','ZenBlend','ZenFade','ZenFloor','CaptureHz','CaptureResolution'])assert(!(k in v));
    await route.stop();
});

test('calibration validates temporary patterns and leaves saved gains alone',async t=>{
    const h=harness(t,{Wled:'192.168.2.1',Red:130});
    const shard=require('../plugins/wled-screen-sync')(h.ctx);
    t.after(()=>shard.stop());
    await shard.start();
    const file=path.join(h.ctx.dir,'runtime','calibration');
    const post=(step,values)=>routeCall(shard.route,'POST','calibrate',{step,values});
    assert.equal((await post(4,[151,100,100,100,100])).code,400);
    assert.equal((await post(7,[120,100,100,100,100])).code,400);
    assert(!fs.existsSync(file));
    const now=Date.now();
    assert.equal((await post(4,[120,100,100,100,100])).code,200);
    const [end,...pattern]=fs.readFileSync(file,'utf8').split(' ').map(Number);
    assert(end>=now+15000&&end<=Date.now()+15000);
    assert.deepEqual(pattern,[4,120,100,100,100,100]);
    assert.equal((await post(7,[120,100,100,100,100,99])).code,400);
    assert.equal((await post(7,[120,100,100,100,100,1001])).code,400);
    assert.equal((await post(7,[120,100,100,100,100,400])).code,200);
    const edges=layout=>routeCall(shard.route,'POST','calibrate',{step:8,values:[100,100,100,100,100],layout});
    assert.equal((await edges([4096,1,0,0,15,0,0,0])).code,400);
    assert.equal((await edges([50,20,50,20,0,0,0,0])).code,400);
    const draft=[50,20,50,20,15,3,1,5];
    assert.equal((await edges(draft)).code,200);
    assert.deepEqual(fs.readFileSync(file,'utf8').split(' ').slice(-8).map(Number),draft);
    assert.equal(h.ctx.config.get().Leds,538);
    assert.equal(h.ctx.config.get().Reference,203);
    assert.equal(h.ctx.config.get().Red,130);
    assert.equal((await post(0)).code,200);
    assert(!fs.existsSync(file));
});

test('guided setup opens on a fresh install until dismissed and survives restart', async t=>{
    const h=harness(t,{});
    const create=()=>require('../plugins/wled-screen-sync/settings')(h.ctx,()=>({}));
    const route=create();
    await route.start();
    assert.equal(h.ctx.config.get().SetupDone,false);
    assert.equal((await routeCall(route,'POST','settings',{SetupDone:'yes'})).code,400);
    await routeCall(route,'POST','settings',{Wled:'192.168.2.1'});
    assert.equal(h.ctx.config.get().SetupDone,false);
    await routeCall(route,'POST','settings',{SetupDone:true});
    assert.equal((await routeCall(create(),'GET','settings')).body.values.SetupDone,true);
    await route.stop();
});
test('upgrading a configured strip skips setup and preserves saved counts',async t=>{
    const h=harness(t,{Wled:'192.168.2.1',TopCount:85});
    const route=require('../plugins/wled-screen-sync/settings')(h.ctx,()=>({}));
    await route.start();
    assert.equal(h.ctx.config.get().SetupDone,true);
    assert.equal(h.ctx.config.get().TopCount,85);
    await route.stop();
});

test('offline MQTT removal retries the original broker and never accepts commands',async t=>{
    const cfg={host:'original',clientId:'tv',password:'private'},clients=[],actions=[];
    const file=path.join(fs.mkdtempSync(path.join(os.tmpdir(),'mqtt-check-')),'pending');
    t.after(()=>fs.rmSync(path.dirname(file),{recursive:true,force:true}));
    let tick,online=true;
    t.mock.method(global,'setInterval',fn=>{tick=fn;return 1;});
    t.mock.method(global,'clearInterval',()=>{tick=null;});
    class Client extends events.EventEmitter{
        constructor(opts){super();this.opts=opts;this.sent=[];clients.push(this);}
        connect(){this.emit(online?'connect':'close');}
        subscribe(topic){this.emit('subscribed',{topic,accepted:true});}
        publish(topic,value,opts){this.sent.push({topic,value,opts});}
        close(){this.closed=true;}
    }
    const create=()=>require('../plugins/wled-screen-sync/ha-buttons')(a=>actions.push(a),()=>({read:()=>cfg,Client}),file);
    const bridge=create();
    bridge.enable(true);
    const first=clients[0];
    online=false;first.emit('close');tick();
    bridge.enable(false);
    assert.match(bridge.status(),/remove/);
    assert(!fs.readFileSync(file,'utf8').includes(cfg.password));
    cfg.host='replacement';online=true;tick();
    const cleanup=clients.at(-1);
    assert.equal(cleanup.opts.host,'original');
    assert.deepEqual(cleanup.sent.slice(1).map(p=>p.topic),first.sent.slice(0,3).map(p=>p.topic));
    assert(cleanup.sent.slice(1).every(p=>p.value===''&&p.opts.retain));
    assert.equal(cleanup.sent[0].value,'offline');
    assert(cleanup.closed&&!tick);
    cleanup.emit('message',{topic:'vetro/tv/ambilight/set',payload:Buffer.from('start')});
    assert.deepEqual(actions,[]);
    bridge.enable(true);
    online=false;clients.at(-1).emit('close');bridge.enable(false);bridge.stop();
    const restored=create();online=true;restored.enable(false);
    assert.equal(clients.at(-1).sent.length,4);
    assert.equal(restored.status(),'Off');
    assert.deepEqual(JSON.parse(fs.readFileSync(file,'utf8')),[]);
    restored.stop();
});

test('MQTT Sync and tuning controls share saved state and never expose wiring or controller settings',async t=>{
    const h=harness(t,{Wled:'192.168.2.1',HaButtons:true});
    const clients=[];
    class Client extends events.EventEmitter{
        constructor(){super();clients.push(this);this.sent=[];}
        connect(){this.emit('connect');}
        subscribe(topic){this.topic=topic;this.emit('subscribed',{topic,accepted:true});}
        publish(topic,value,opts){this.sent.push({topic,value,opts});}
        close(){}
    }
    const route=require('../plugins/wled-screen-sync/settings')(h.ctx,()=>({}),v=>bridge.publishState(v));
    const bridge=require('../plugins/wled-screen-sync/ha-buttons')(()=>assert.fail(),()=>({
        Client,read:()=>({host:'local',clientId:'tv1'})
    }),null,{read:route.values,write:route.remote});
    t.after(()=>bridge.stop());
    await route.start();bridge.enable(true);
    const c=clients[0],configs=c.sent.filter(x=>x.topic.endsWith('/config')).map(x=>JSON.parse(x.value));
    assert.equal(configs.length,13);
    assert.equal(configs.find(x=>x.name==='Ambilight Sync').payload_off,'sync=OFF');
    const state=()=>JSON.parse(c.sent.filter(x=>x.topic.endsWith('/state')).at(-1).value);
    assert.equal(state().sync,'ON');
    const msg=(payload,opts)=>c.emit('message',{topic:c.topic,payload:Buffer.from(payload),...opts});
    for(const payload of ['sync=OFF','brightness=62.0','mode=Screen + TV audio','source=hybrid','smoothing=2000','audio_profile=music','glow=5','blend=28','saturation=180','audio_intensity=65'])msg(payload);
    msg('sync=ON',{retained:true});msg('sync=ON',{duplicate:true});
    for(const invalid of ['brightness=101','brightness=1.5','Wled=192.168.2.2','sync=true','mode=bad','HaButtons=false'])msg(invalid);
    await new Promise(resolve=>setImmediate(resolve));
    assert.deepEqual(state(),{sync:'OFF',brightness:62,mode:'Screen + TV audio',source:'Hybrid (full picture + TV sampler)',smoothing:2000,audio_profile:'Music',glow:5,blend:28,saturation:180,audio_intensity:65});
    assert.equal(h.ctx.config.get().Wled,'192.168.2.1');
    assert.equal(h.ctx.config.get().Sync,false);
    assert.equal(h.writes.length,1);
    await routeCall(route,'POST','settings',{Sync:true});
    assert.equal(state().sync,'ON');
    bridge.enable(false);
    assert.equal(c.sent.filter(x=>x.value===''&&x.opts.retain).length,14);
    await route.stop();
});

test('Capture illustration uses native four-read rules and sampler per-edge selection', () => {
    const panel = fs.readFileSync(path.join(root,'plugins/wled-screen-sync/panel.html'),'utf8');
    const rules = panel.slice(panel.indexOf('function previewYuv('),panel.indexOf('var zoneLayout='));
    const {zoneSum, samplerEdge, edgeColor} = Function(rules+';return {zoneSum,samplerEdge,edgeColor}')();
    const reads = [[40,128,128],[60,128,128],[100,128,128],[200,170,128]];
    assert.deepEqual(zoneSum(reads,'average'),[267,512,512]);
    assert.deepEqual(zoneSum(reads,'side'),[400,554,512]);
    assert.deepEqual(zoneSum(reads,'median'),[320,512,512]);
    assert.deepEqual(zoneSum(reads,'weighted'),[296,528,512]);
    assert.deepEqual(zoneSum(reads,'inner'),[800,680,512]);
    const split = [[230,128,128],[80,80,140],[90,130,190],[60,128,128]];
    assert.deepEqual(zoneSum(split,'average'),[460,466,586]);
    assert.deepEqual(zoneSum(split,'accent'),[360,520,760]);
    assert.deepEqual(zoneSum(split,'highlight'),[920,512,512]);
    const spots = [[240,20,10],[210,210,210]];
    const mapped = samplerEdge(spots,3,true);
    assert.deepEqual(mapped,[spots[0],[225,115,110],spots[1]]);
    assert.deepEqual(samplerEdge(spots,3,false),[spots[0],spots[0],spots[1]]);
    assert.deepEqual(edgeColor(mapped,'side',true),[225,115,110]);
    assert.deepEqual(edgeColor(mapped,'highlight',true),spots[1]);
    assert.deepEqual(edgeColor(mapped,'accent',true),spots[0]);
    assert.equal(edgeColor(mapped,'accent',false),null);
    assert.equal(edgeColor(mapped,'median',true),null);
});

test('Capture preview keeps draft layout and confirmed HDR during fallback and retries', () => {
    const panel = fs.readFileSync(path.join(root,'plugins/wled-screen-sync/panel.html'),'utf8');
    const rules = panel.slice(panel.indexOf('var captureInfo='),panel.indexOf('function showsOutput('));
    const preview = Function(rules+';return function(v,data,text){captureSummary(data,text);return captureLayout(v,538,captureInfo.hdr);}')();
    const v={Source:'hybrid',Hdr:'auto',ZonesMode:'custom',Zones:64,Fallback:8};
    const expected={sampler:false,hybrid:true,hdr:true,zones:64,probes:4};
    assert.deepEqual(preview(v,{tvHdr:true},'960x540 video plane, 538 regions, SDR BT.709'),expected);
    assert.deepEqual(preview(v,{},'TV sampled RGB, 16 regions'),expected);
    assert.deepEqual(preview(v,{state:'starting'},''),expected);
    assert.equal(preview({...v,Hdr:'off'},{tvHdr:true},'HDR10 PQ').hdr,false);
    assert.equal(preview({...v,Hdr:'on'},{tvHdr:false},'SDR BT.709').hdr,true);
    assert.equal(preview(v,{tvHdr:false},'HDR10 PQ').hdr,false);
    assert.equal(preview({...v,Source:'sampler'},{tvHdr:true},'16 regions').probes,8);
    assert.equal(preview({...v,Source:'auto'},{},'TV sampled RGB, 16 regions').sampler,false);
});
