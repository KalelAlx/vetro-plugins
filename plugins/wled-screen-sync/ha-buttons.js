'use strict';
// Vetro API v1 has no shard MQTT hook. Reuse the installed service modules,
// leaving Vetro's own connection, rules and client ID untouched.
function runtime(){
    var service='/opt/usr/apps/vetrotvapp/res/wgt/service/';
    var bridge=require(service+'mqtt-bridge.js');
    return {read:bridge.readConfig,Client:require(service+'mqtt.js').MqttClient};
}
module.exports=function(action,load){
    var client=null,timer=null,key=null,status='Off',ready=false,busy=false,last=0;
    var command='',availability='',discovery=[];
    var actions=['start','stop','restart'];
    function close(){
        var old=client;
        client=null;ready=false;key=null;
        if(!old)return;
        try{
            old.publish(availability,'offline',{retain:true});
            discovery.forEach(function(t){old.publish(t,'',{retain:true});});
        }catch(e){}
        try{old.close();}catch(e){}
    }
    function sync(){
        try {
            var api=(load||runtime)(),cfg=api.read();
            if(!cfg||cfg.enabled===false||!cfg.host){
                close();status='Waiting for Vetro MQTT';return;
            }
            if(!cfg.clientId){
                close();status='Save the MQTT connection in Vetro to create a device ID';return;
            }
            var id=encodeURIComponent(cfg.clientId).replace(/%/g,'_');
            var base=(cfg.topicPrefix||'vetro')+'/'+id+'/ambilight';
            var next=require('crypto').createHash('sha256').update(JSON.stringify(cfg)).digest('hex');
            if(client && next===key)return;
            close();
            key=next;status='Connecting';
            command=base+'/set';availability=base+'/availability';
            discovery=actions.map(function(a){return 'homeassistant/button/'+id+'/ambilight_'+a+'/config';});
            var c=new api.Client({
                host:cfg.host,port:cfg.port||(cfg.tls?8883:1883),tls:cfg.tls===true,ca:cfg.ca||undefined,
                username:cfg.username,password:cfg.password,clientId:'amb-'+require('crypto').createHash('sha256').update(id).digest('hex').slice(0,18),
                will:{topic:availability,payload:'offline',retain:true}
            });
            client=c;
            c.on('connect',function(){if(client===c)c.subscribe(command);});
            c.on('subscribed',function(r){
                if(client!==c||r.topic!==command)return;
                if(!r.accepted){status='Broker refused the command subscription';return;}
                actions.forEach(function(a,i){
                    var button={name:'Ambilight '+a.charAt(0).toUpperCase()+a.slice(1),
                        unique_id:id+'_ambilight_'+a,command_topic:command,payload_press:a,retain:false,
                        availability_topic:availability,device:{identifiers:[id],name:cfg.deviceName||'Vetro'}};
                    c.publish(discovery[i],JSON.stringify(button),{retain:true});
                });
                c.publish(availability,'online',{retain:true});
                ready=true;status='Connected';
            });
            c.on('message',function(m){
                if(c!==client||!ready||busy||m.topic!==command||m.retained||m.duplicate||m.payload.length>16)return;
                var a=m.payload.toString('utf8').trim().toLowerCase();
                if(actions.indexOf(a)<0||Date.now()-last<500)return;
                last=Date.now();busy=true;
                Promise.resolve().then(function(){
                    if(c===client && ready)return action(a);
                }).then(function(result){
                    if(c===client && result)status=result.ok?'Connected · '+a+' accepted':'Command failed: '+a;
                },function(){if(c===client)status='Command failed: '+a;}).then(function(){busy=false;});
            });
            c.on('error',function(){if(c===client)status='MQTT connection error';});
            c.on('close',function(){
                if(c===client){ready=false;client=null;status='Reconnecting';}
            });
            c.connect();
        }catch(e){close();status='Vetro MQTT service unavailable';}
    }
    function stop(){clearInterval(timer);timer=null;close();status='Off';}
    return {stop:stop,status:function(){return status;},enable:function(on){
        if(!on){stop();return;}
        if(!timer){sync();timer=setInterval(sync,10000);}
    }};
};
