'use strict';
module.exports = function(ctx) {
    var fs = require('fs'), path = require('path'), isPrivateIpv4 = require('./target');
    var detail = {}, timer, busy = false, active = false, captureEnabled = true;
    var unit = 'vetro-ambilight-studio.service';
    var runtimeDir = path.join(ctx.dir,'runtime');
    var calibration=path.join(runtimeDir,'calibration');
    var heartbeat = path.join(runtimeDir,'capture-heartbeat');
    var failures=0, nextCheck=0, startedAt=0, failedStarts=false, epoch=0, checks=Promise.resolve();
    var validationFailures=0, nextValidation=0;
    function settings(){return ctx.config.get() || {};}
    function hasTarget(){return isPrivateIpv4(settings().Wled);}
    function shouldRun(){return active && captureEnabled && hasTarget();}
    function queue(job){
        var result=checks.then(job);
        checks=result.catch(function(){});
        return result;
    }
    function clearRuntime(){
        ['rate.txt','preview.b64','calibration'].forEach(function(name){
            try{fs.unlinkSync(path.join(runtimeDir,name));}catch(e){}
        });
    }
    function clearHeartbeat(){
        try{fs.unlinkSync(heartbeat);}catch(e){}
    }
    function refreshHeartbeat(){
        var tmp=heartbeat+'.tmp';
        try {
            fs.writeFileSync(tmp,'',{flag:'wx',mode:384});
            fs.renameSync(tmp,heartbeat);
        } catch(e) {
            try{fs.unlinkSync(tmp);}catch(cleanup){}
            throw e;
        }
    }
    // Revoking the heartbeat asks the output loop to drain its worker.
    // Never signal an in-flight Samsung read or reuse an ambiguous unit.
    function stopUnit(){
        clearHeartbeat();
        var cmd='i=0; while [ "$i" -lt 32 ]; do '+
            'state=$(systemctl show -p ActiveState -p MainPID '+unit+' 2>/dev/null); '+
            'case "$state" in *MainPID=0*) case "$state" in *ActiveState=inactive*|*ActiveState=failed*) echo stopped; exit 0;; esac;; esac; '+
            'if [ -z "$state" ] && [ "$(systemctl show -p LoadState '+unit+' 2>/dev/null)" = "LoadState=not-found" ]; then echo stopped; exit 0; fi; '+
            'i=$((i+1)); sleep 0.1; done; exit 1';
        return ctx.execute(cmd,5000).then(function(result){
            if(result.timed_out || result.exit_code!==0 || (result.stdout||'').trim()!=='stopped')
                throw Error('Capture stop timed out waiting for the previous helper to exit');
        });
    }
    function stopFailed(generation,error){
        if(generation===epoch)detail={stdout:error.message,state:'stop-failed'};
    }
    function resetBudget(){failures=0;startedAt=0;nextCheck=0;failedStarts=false;}
    function failure(message){
        startedAt=0;
        failures++;
        nextCheck=Date.now()+Math.min(60000,5000*Math.pow(2,failures-1));
        if(failures>=5){failedStarts=true;captureEnabled=false;clearHeartbeat();}
        detail={stdout:failedStarts?'Capture helper failed five attempts. Press Start to retry.':message+'; retry delayed',state:failedStarts?'failed':'backoff'};
    }
    function quote(value){return "'"+String(value).replace(/'/g,"'\\''")+"'";}
    function ensureRuntimeDir(){
        var st;
        try {st=fs.lstatSync(runtimeDir);}catch(e){if(e.code!=='ENOENT')throw e;}
        if(st){
            if(st.isSymbolicLink()||!st.isDirectory())throw Error('Unsafe runtime directory');
            if((st.mode & 511)!==448)fs.chmodSync(runtimeDir,448);
        } else fs.mkdirSync(runtimeDir,448);
    }
    function writeAsset(name,body){
        var tmp=path.join(ctx.dir,name+'.new'), target=path.join(ctx.dir,name);
        fs.writeFileSync(tmp,body);
        fs.renameSync(tmp,target);
    }
    function readRuntime(){
        try { if(!fs.existsSync(path.join(runtimeDir,'rate.txt'))) return {}; return {stdout:fs.readFileSync(path.join(runtimeDir,'rate.txt'),'utf8'),exit_code:0,timed_out:false}; } catch(e){return {stdout:'Capture status unavailable',exit_code:1,error:e.message};}
    }
    var hdrFile = path.join(ctx.dir,'hdr-state'), recoveryFile = path.join(ctx.dir,'picture-recovery-until'), hdrTimer, readingHdr = false, tvHdr = null;
    function readHdr() {
        if (readingHdr || !shouldRun() || settings().Lighting==="tv-audio") return;
        readingHdr = true;
        ctx.execute('busctl --system call org.tizen.tv.avoc /org/tizen/tv/avoc org.tizen.tv.avoc.AvOutputControl GetHdrStatus',2000).then(function(r){
            var m = /^[iyu]{2}\s+([01])\s+0\s*$/.exec(r.stdout || '');
            if (shouldRun() && settings().Lighting!=="tv-audio" && r.exit_code === 0 && m) {
                tvHdr=m[1]==='1';
                var old=''; try{old=fs.readFileSync(hdrFile,'utf8');}catch(e){}
                if(old!==m[1]){
                    fs.writeFileSync(hdrFile+'.tmp',m[1]);
                    fs.renameSync(hdrFile+'.tmp',hdrFile);
                }
            }
        }).catch(function(){}).then(function(){readingHdr=false;});
    }
    function tickRuntime(){
        if(!shouldRun())return;
        try{refreshHeartbeat();}catch(e){
            detail={stdout:'Capture heartbeat unavailable',state:'checking'};
            return;
        }
        readHdr();
    }
    function validationFailed(generation,error){
        if(generation!==epoch)return;
        captureEnabled=false;
        clearHeartbeat();clearRuntime();
        var message='WLED controller validation failed: '+error.message;
        validationFailures++;
        if(validationFailures>=5){
            detail={stdout:message+'. Press Start to retry.',state:'failed'};
            return;
        }
        var delay=5000*Math.pow(2,validationFailures-1);
        nextValidation=Date.now()+delay;
        detail={stdout:message+'. Retrying in '+delay/1000+' seconds.',state:'validation-backoff'};
    }
    function startAfterValidation(generation){
        nextValidation=0;
        return settingsRoute.start().then(function(){
            if(!active || generation!==epoch)return;
            validationFailures=0;
            resetBudget();
            captureEnabled=true;
            if(hasTarget()){tickRuntime();return check(true);}
            clearHeartbeat();clearRuntime();detail={stdout:'Select a private IPv4 WLED target',state:'waiting'};
            return queue(stopUnit).catch(function(e){stopFailed(generation,e);});
        },function(error){validationFailed(generation,error);});
    }
    function poll(){
        if(active && nextValidation && Date.now()>=nextValidation){
            return startAfterValidation(epoch);
        }
        return check();
    }
    function check(force){
        if((!force && busy) || !shouldRun() || Date.now()<nextCheck)return checks;
        busy=true;
        var generation=epoch;
        return queue(function(){
            if(generation!==epoch || !shouldRun())return;
            return ctx.execute('systemctl is-active '+unit+' || true',3000).then(function(r){
                if(generation!==epoch || !shouldRun())return;
                if(r.timed_out || r.exit_code!==0)throw Error('Unit status unavailable');
                var state=(r.stdout||'').trim();
                if(state==='active'){
                    if(startedAt && Date.now()-startedAt>=15000){failures=0;startedAt=0;}
                    detail=readRuntime();
                    return;
                }
                if(['inactive','failed','unknown'].indexOf(state)<0){
                    detail={stdout:'Waiting for capture service transition',state:'checking'};
                    return;
                }
                if(startedAt){failure('Helper exited during startup');return;}
                refreshHeartbeat();
                var exe=path.join(ctx.dir,'Colour.dll');
                var cmd='systemctl reset-failed '+unit+' 2>/dev/null; systemd-run --unit='+unit+' /usr/bin/dotnet '+quote(exe)+' --status-dir '+quote(runtimeDir);
                return ctx.execute(cmd,8000).then(function(start){
                    if(generation!==epoch || !shouldRun())return;
                    if(start.timed_out || start.exit_code!==0){failure('Could not launch helper');return;}
                    startedAt=Date.now();detail={stdout:'Capture starting',state:'starting'};
                },function(){
                    if(generation===epoch && shouldRun())failure('Helper launch failed');
                });
            });
        }).catch(function(e){
            if(generation!==epoch)return;
            // A failed status query does not establish that the helper crashed.
            nextCheck=Date.now()+5000;
            detail={stdout:e.message,state:'checking'};
        }).then(function(){busy=false;});
    }
    function captureAction(action){
        if(!active)throw Error('Ambilight Studio is disabled');
        if(action==='stop'){
            var stopEpoch=++epoch;
            nextValidation=0;
            captureEnabled=false;resetBudget();clearHeartbeat();clearRuntime();
            detail={stdout:'Capture stopping',state:'stopping'};
            return queue(stopUnit).then(function(){
                if(stopEpoch===epoch){
                    clearRuntime();
                    detail={stdout:'Capture stopped',state:'stopped'};
                }
                return {ok:stopEpoch===epoch,state:detail.state};
            },function(e){stopFailed(stopEpoch,e);throw e;});
        } else if(action==='start' || action==='restart'){
            if(action==='start' && shouldRun() && detail.state!=='stop-failed'){
                return Promise.resolve({ok:true,state:detail.state||'active'});
            }
            if(!active || !hasTarget())throw Error('Enable the Shard and select a WLED target first');
            var generation=++epoch;
            nextValidation=0;validationFailures=0;
            captureEnabled=false;clearHeartbeat();clearRuntime();
            if(action==='restart'){
                detail={stdout:'Capture stopping',state:'stopping'};
            } else detail={stdout:'Validating WLED controller',state:'checking'};
            return queue(function(){if(generation===epoch)return stopUnit();}).then(function(){
                if(generation!==epoch)return;
                if(action==='restart'){
                    fs.writeFileSync(recoveryFile+'.tmp',String(Date.now()+8000));
                    fs.renameSync(recoveryFile+'.tmp',recoveryFile);
                }
                return startAfterValidation(generation);
            }).then(function(){
                return {ok:generation===epoch && captureEnabled && !failures && detail.state!=='checking',state:detail.state||'active'};
            },function(e){stopFailed(generation,e);throw e;});
        } else throw Error('Unknown capture action');
    }
    var buttons=require('./ha-buttons')(captureAction,null,path.join(runtimeDir,'mqtt-cleanup.json'),{
        read:function(){return settingsRoute.values();},
        write:function(patch){return settingsRoute.remote(patch);}
    });
    function syncMode(next,previous){
        buttons.enable(active && next.HaButtons===true);
        buttons.publishState(next);
        if(!next.Sync)try{fs.unlinkSync(calibration);}catch(e){}
        if(next.Wled===previous.Wled)return;
        try{fs.unlinkSync(calibration);}catch(e){}
        if(!hasTarget()){
            var generation=++epoch;
            nextValidation=0;
            clearHeartbeat();clearRuntime();detail={stdout:'Select a private IPv4 WLED target',state:'waiting'};
            return queue(stopUnit).catch(function(e){stopFailed(generation,e);});
        }else if(active && captureEnabled){resetBudget();tickRuntime();check(true);}
    }
    var settingsRoute = require("./settings.js")(ctx,function(){return Object.assign({},detail,{tvHdr:tvHdr,mqtt:buttons.status(),controls:buttons.values()});},syncMode);
    function json(res,value,code) {
        res.writeHead(code || 200,{'Content-Type':'application/json','Cache-Control':'no-store'});
        res.end(JSON.stringify(value));
    }
    function route(req,res,sub) {
        if (sub === "ui") return settingsRoute(req,res,sub);
        if ((sub !== 'capture-action' && sub !== 'calibrate') || req.method !== 'POST') return settingsRoute(req,res,sub);
        var chunks=[],size=0,done=false;
        req.on('error',function(){done=true;});
        req.on('data',function(chunk){
            if(done)return;
            var buf=Buffer.isBuffer(chunk)?chunk:new Buffer(String(chunk),'utf8');
            size+=buf.length;
            if(size>128){
                done=true;
                json(res,{error:'Invalid capture action'},400);
                if(typeof req.destroy==='function')req.destroy();
                return;
            }
            chunks.push(buf);
        });
        req.on('end',function(){
            if(done)return;
            done=true;
            try {
                var body=Buffer.concat(chunks).toString('utf8');
                var data=JSON.parse(body);
                if(sub==='calibrate'){
                    if(data.step===0){
                        if(fs.existsSync(calibration))fs.unlinkSync(calibration);
                    }else{
                        if(!shouldRun())throw Error('Start capture before calibration');
                        if(settings().Sync===false)throw Error('Enable Sync output before calibration');
                        var limits=[8,150,150,150,250,200], draft=data.values;
                        if(data.step===7)limits.push(1000);
                        if(!Array.isArray(draft)||draft.length!==limits.length-1 ||
                           ![data.step].concat(draft).every(function(n,i){
                               return typeof n==='number'&&n===Math.floor(n)&&n>=(i===0?1:i===4?50:i===6?100:0)&&n<=limits[i];
                           }))return json(res,{error:'Invalid calibration'},400);
                        if(data.layout!==undefined){
                            var layout=data.layout,max=[4096,4096,4096,4096,15,3,1,4095];
                            if(data.step!==8||!Array.isArray(layout)||layout.length!==8||
                               !layout.every(function(n,i){return Number.isInteger(n)&&n>=0&&n<=max[i];}))
                                return json(res,{error:'Invalid strip layout'},400);
                            var counts=layout.slice(0,4);
                            if(counts.reduce(function(sum,n){return sum+n;},0)>4096||
                               !counts.some(function(n,i){return n&&(layout[4]&(1<<i));}))
                                return json(res,{error:'Invalid edge counts'},400);
                            draft=draft.concat(layout);
                        }
                        var tmp=calibration+'.tmp';
                        try{
                            fs.writeFileSync(tmp,[Date.now()+15000,data.step].concat(draft).join(' '),{flag:'wx',mode:384});
                            fs.renameSync(tmp,calibration);
                        }finally{try{fs.unlinkSync(tmp);}catch(e){}}
                    }
                    return json(res,{ok:true});
                }
                var action=data.action;
                captureAction(action).then(function(result){json(res,result);},function(e){json(res,{error:e.message},500);});
            } catch(e){json(res,{error:e.message},400);}
        });
        return true;
    }
    return {route:route,start:function(){
        ensureRuntimeDir();
        var startEpoch=++epoch;
        active=true;captureEnabled=false;resetBudget();
        validationFailures=0;nextValidation=0;
        clearInterval(timer);clearInterval(hdrTimer);timer=null;hdrTimer=null;
        clearHeartbeat();clearRuntime();
        return queue(stopUnit).then(function(){
            if(!active || startEpoch!==epoch)return;
            writeAsset('Colour.dll',new Buffer(fs.readFileSync(path.join(__dirname,'payload.b64'),'utf8'),'base64'));
            writeAsset('Colour.runtimeconfig.json',fs.readFileSync(path.join(__dirname,'Colour.runtimeconfig.json'),'utf8'));
            writeAsset('Colour.deps.json',fs.readFileSync(path.join(__dirname,'Colour.deps.json'),'utf8'));
            buttons.enable(settings().HaButtons===true);
            hdrTimer=setInterval(tickRuntime,2000);timer=setInterval(poll,5000);
            return startAfterValidation(startEpoch);
        },function(e){stopFailed(startEpoch,e);throw e;});
    },stop:function(){
        var generation=++epoch, helperStopped=false;
        nextValidation=0;
        active=false;captureEnabled=false;clearInterval(timer);clearInterval(hdrTimer);timer=null;hdrTimer=null;
        buttons.stop();
        settingsRoute.pause();
        clearHeartbeat();clearRuntime();
        detail={stdout:'Capture stopping',state:'stopping'};
        return queue(stopUnit).then(function(){
            if(generation!==epoch)return;
            helperStopped=true;
            clearRuntime();detail={stdout:'Capture stopped',state:'stopped'};
        },function(e){stopFailed(generation,e);}).then(function(){
            if(generation!==epoch || !helperStopped)return;
            return settingsRoute.stop().catch(function(e){
                if(generation!==epoch)return;
                if(detail.state==='stop-failed')detail.stdout+='; WLED power restore pending: '+e.message;
                else detail={stdout:e.message,state:'restore-pending'};
            });
        });
    },status:function(){return detail;}};
};
