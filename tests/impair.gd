extends SceneTree
# Isolated Godot ENet transport experiment, NOT a LanCrew game or FRP test.
# Bind all three sockets to loopback only, accept only the two known participants.
func _initialize():
    run.call_deferred()

func run():
    var local = "127.0.0.1"
    var server = ENetConnection.new()
    var client = ENetConnection.new()
    var relay = PacketPeerUDP.new()
    if server.create_host_bound(local,0,1)!=OK or client.create_host_bound(local,0,1)!=OK or relay.bind(0,local)!=OK:
        quit(2);return
    var a = server.get_local_port()
    var b = client.get_local_port()
    var outbound = client.connect_to_host(local,relay.get_local_port())
    var inbound = null
    var rtt = int(OS.get_environment("SIM_RTT"))
    var loss = int(OS.get_environment("SIM_LOSS"))
    var stall = int(OS.get_environment("SIM_STALL"))
    var rng = RandomNumberGenerator.new()
    rng.seed=291799
    var start=Time.get_ticks_msec()
    var ready=0
    var q=[]
    var seen=0
    var dropped=0
    var withheld=0
    var sent=[0,0]
    var received=[0,0]
    var last=0
    var goal=64
    while Time.get_ticks_msec()-start < 115000:
        var now=Time.get_ticks_msec()
        var elapsed=now-ready if ready else 0
        var freeze=elapsed>=900 and elapsed<900+stall
        while relay.get_available_packet_count()>0:
            var data=relay.get_packet()
            var port=relay.get_packet_port()
            if relay.get_packet_ip()!=local or (port!=a and port!=b):continue
            var lag=0
            if ready and elapsed<6000+stall:
                seen+=1
                if rng.randi_range(0,99)<loss:
                    dropped+=1;continue
                lag=int(rtt*0.5)+rng.randi_range(0,20)
            q.append([now+lag,b if port==a else a,data])
        while q.size() and q[0][0]<=now:
            var packet=q.pop_front()
            if relay.set_dest_address(local,packet[1])!=OK or relay.put_packet(packet[2])!=OK:
                quit(7);return
        for i in range(2):
            if i==0 and freeze:
                withheld+=1;continue
            var net=server if i==0 else client
            var event=net.service(0)
            if event[0]==ENetConnection.EVENT_CONNECT:
                event[1].set_timeout(32,60000,60000)
                if i==0:inbound=event[1]
            if event[0]==ENetConnection.EVENT_DISCONNECT:
                print("DISCONNECT ",elapsed," sent ",sent," received ",received);quit(3);return
            if event[0]==ENetConnection.EVENT_RECEIVE:
                var expected=str(1-i)+":"+str(received[i])
                if event[1].get_packet().get_string_from_utf8()!=expected:
                    print("ORDER ERROR ",expected);quit(4);return
                received[i]+=1
        if inbound and outbound.get_state()==ENetPacketPeer.STATE_CONNECTED:
            if not ready:ready=now
            for i in range(2):
                if (i==0 and freeze) or sent[i]>=goal or elapsed<sent[i]*70:continue
                var peer=inbound if i==0 else outbound
                if peer.send(0,(str(i)+":"+str(sent[i])).to_utf8_buffer(),ENetPacketPeer.FLAG_RELIABLE)!=OK:
                    quit(5);return
                sent[i]+=1
            if received==[goal,goal] and sent==received:
                if not last:last=now
                if now-last>750 and q.is_empty():
                    print("RECOVER rttSetting=",rtt," lossSetting=",loss," stallMs=",stall," serverServiceSkips=",withheld," dropped=",dropped," sampled=",seen," ordered=",received," elapsedMs=",elapsed)
                    quit(0 if (not loss or dropped>0) and (not stall or withheld>0) else 8);return
        await create_timer(0.005).timeout
    print("TIMEOUT sent=",sent," received=",received);quit(6)
