extends SceneTree
# Endpoints and relay are loopback-only. Ordinary heartbeat-sized messages are
# independent on channel 1; no protocol, socket or timeout changes in the game.
func _initialize():
    run.call_deferred()

func run():
    var ip='127.0.0.1'
    var server=ENetConnection.new()
    var client=ENetConnection.new()
    var relay=PacketPeerUDP.new()
    if server.create_host_bound(ip,0,1,2)!=OK or client.create_host_bound(ip,0,1,2)!=OK or relay.bind(0,ip)!=OK:
        quit(2);return
    var dst=server.get_local_port()
    var src=client.get_local_port()
    var outbound=client.connect_to_host(ip,relay.get_local_port(),2)
    var inbound=null
    var start=Time.get_ticks_msec()
    var ready=-1
    var duration=int(OS.get_environment('CREW_BLACKOUT_MS'))
    var pulse=OS.get_environment('CREW_SECOND_CHANNEL')=='1'
    var cut_end=1000+duration
    var goal=int(duration/200.0)+12
    var sent=0
    var rx=[0,0]
    var first=[-1,-1]
    var fresh=[-1,-1]
    var complete=[-1,-1]
    var dropped=0
    var next_pulse=0
    while Time.get_ticks_msec()-start < 130000:
        var now=Time.get_ticks_msec()
        var elapsed=now-ready if ready>=0 else 0
        var since=elapsed-cut_end
        while relay.get_available_packet_count()>0:
            var data=relay.get_packet()
            var port=relay.get_packet_port()
            if relay.get_packet_ip()!=ip or (port!=src and port!=dst):continue
            if elapsed>=1000 and since<0:
                dropped+=1;continue
            if relay.set_dest_address(ip,src if port==dst else dst)!=OK or relay.put_packet(data)!=OK:
                quit(3);return
        for i in range(2):
            var net=server if i==0 else client
            for _n in range(64):
                var ev=net.service(0)
                if ev[0]==ENetConnection.EVENT_NONE:break
                if ev[0]==ENetConnection.EVENT_CONNECT:
                    ev[1].set_timeout(32,60000,60000)
                    if i==0:inbound=ev[1]
                if ev[0]==ENetConnection.EVENT_DISCONNECT:
                    print('DISCONNECT ',elapsed);quit(4);return
                if ev[0]==ENetConnection.EVENT_RECEIVE:
                    var packet=ev[1].get_packet().get_string_from_utf8()
                    # service() returns [event, peer, data, channel], not channel at index 2.
                    if ev[3]==1:
                        if not pulse or not packet.begins_with('p:'):quit(7);return
                        if int(packet.substr(2))>=cut_end and fresh[i]<0:fresh[i]=since
                    else:
                        if ev[3]!=0 or packet!=str(1-i)+':'+str(rx[i]):
                            print('unexpected packet channel=',ev[3],' data=',ev[2],' sample=',packet);quit(5);return
                        if since>=0 and first[i]<0:first[i]=since
                        rx[i]+=1
                        if rx[i]==goal:complete[i]=since
        if inbound and outbound.get_state()==ENetPacketPeer.STATE_CONNECTED:
            if ready<0:ready=now
            var peers=[inbound,outbound]
            if elapsed>=sent*200 and sent<goal:
                for i in range(2):
                    if peers[i].send(0,(str(i)+':'+str(sent)).to_utf8_buffer(),ENetPacketPeer.FLAG_RELIABLE)!=OK:quit(6);return
                sent+=1
            if pulse and elapsed>=next_pulse:
                next_pulse=elapsed+200
                for peer in peers:
                    if peer.send(1,('p:'+str(elapsed)).to_utf8_buffer(),0)!=OK:quit(8);return
            if since>3000 and sent==goal and rx==[goal,goal] and (not pulse or fresh.min()>=0):
                print('RECOVER blackoutMs=',duration,' independentPulse=',pulse,' dropped=',dropped,' firstFreshPulseMs=',fresh,' firstReliableMs=',first,' allReliableMs=',complete,' ordered=',rx)
                quit(0 if dropped>0 and first.min()>=0 else 9);return
        await create_timer(0.005).timeout
    print('TIMEOUT ',rx,' ',first,' ',fresh);quit(10)
