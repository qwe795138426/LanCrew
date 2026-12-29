extends SceneTree
# Local-only relay; never contact a real room. Drop every datagram in both directions.
func _initialize():
    run.call_deferred()

func run():
    var server = ENetConnection.new()
    var client = ENetConnection.new()
    var relay = PacketPeerUDP.new()
    var ip = "127.0.0.1"
    if server.create_host_bound(ip,0,1) != OK or client.create_host_bound(ip,0,1) != OK or relay.bind(0,ip) != OK:
        quit(2);return
    var dst = server.get_local_port()
    var src = client.get_local_port()
    var outbound = client.connect_to_host(ip,relay.get_local_port())
    var inbound = null
    var start = Time.get_ticks_msec()
    var ready = 0
    var dropped = 0
    var sent = 0
    var rx = [0,0]
    var limit = int(OS.get_environment("CREW_TIMEOUT_MS"))
    var duration = int(OS.get_environment("CREW_BLACKOUT_MS"))
    # ENet tests timeouts when a retransmission becomes due, not on an exact wall clock.
    while Time.get_ticks_msec()-start < max(120000,duration+40000):
        var now = Time.get_ticks_msec()
        var elapsed = now-ready if ready else 0
        while relay.get_available_packet_count()>0:
            var data = relay.get_packet()
            var port = relay.get_packet_port()
            if port != dst and port != src: continue
            if elapsed>=1000 and elapsed<1000+duration:
                dropped+=1;continue
            relay.set_dest_address(ip,src if port==dst else dst)
            relay.put_packet(data)
        for net in [server,client]:
            var event=net.service(0)
            if event[0]==ENetConnection.EVENT_CONNECT:
                event[1].set_timeout(32 if limit>20000 else 24,limit,limit)
                if net==server:inbound=event[1]
            if event[0]==ENetConnection.EVENT_DISCONNECT:
                print("DISCONNECT limit=",limit," elapsed=",elapsed," dropped=",dropped)
                quit(0 if elapsed>=limit and elapsed<duration+1000 else 3);return
            if event[0]==ENetConnection.EVENT_RECEIVE:
                var i=0 if net==server else 1
                if event[1].get_packet().get_string_from_utf8()!=str(rx[i]):
                    quit(4);return
                rx[i]+=1
        if inbound and outbound.get_state()==ENetPacketPeer.STATE_CONNECTED:
            if not ready:ready=now
            if elapsed>=sent*200 and sent<duration/200+12:
                for peer in [inbound,outbound]:peer.send(0,str(sent).to_utf8_buffer(),ENetPacketPeer.FLAG_RELIABLE)
                sent+=1
            if elapsed>duration+3000 and dropped>0 and rx[0]==sent and rx[1]==sent:
                print("RECOVER limit=",limit," blackout=",duration," elapsed=",elapsed," dropped=",dropped," reliable ordered=",rx)
                quit(0 if limit>duration else 5);return
        await create_timer(0.005).timeout
    quit(6)
