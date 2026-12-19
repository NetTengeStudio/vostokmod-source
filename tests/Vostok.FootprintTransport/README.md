# Calm swept boot: offline SP persistence and Hybrid transport

From the repository root (.NET 8, reference packages for 1.15.40.0):

```sh
dotnet run --project tests/Vostok.FootprintTransport -c Release -p:GameVersion=1.15.40.0
```

This is an executable, deterministic component test, not Barotrauma.exe or DedicatedServer.exe. The executable contains real mod source. Its publisher, normal client, late observer and prediction probe have independently created fields, topologies and links; only serialized packets cross a peer boundary. A separate SP run has no publisher, replica, queues or predictions.

* A level hard surface starts with 400 mm of undisturbed snow at 160 kg/m³. A supported boot traverses 270 mm under 500 N in 0.30 s, then unloads. The fixture prescribes native sole poses and support, not a depression value. `WeighPatch → StampTrackedBoot → CommitContactStep` and the normal weather/gravity/elastic recovery run in the production field. There is no wind, snowfall or subsequent traffic.
* Compare the same six physical nodes (hard chain, node index, topology epoch) before load, just after release, and after 2/5/10 s. Elastic bearing recovery is measured separately from permanent tread. A retained CPU profile atlas checks the actual half-float tread texels every tick, including between the three checkpoints, once that peer has received the completed footprint. There is no GPU frame or assertion about final compositing.
* Each direction has an ordered reliable carrier for SnowLink state or cumulative ACKs. First datagram loss adds carrier retransmission delay and head-of-line blocking without an application duplicate. A separate unordered HOT queue drops the first datagram and every fourth. The specified 50/150/300 ms are **one-way** base delay plus seeded ±30% jitter. Simulated transport and game-level routing are not real sockets, Lidgren or native game input.
* Publisher uses the real committed snapshot/delta encoder. Production SnowLink fragments/reassembles; SnowReplica validates/apply/publishes. HOT uses the production impulse codec and presentation event, never a persistent field write. The late observer joins half a second after unloading, gets no historical HOT, and must converge. The normal MP boot is authority-only; a separate, explicitly synthetic client-side stress probe contributes a genuine nonempty predicted footprint and must retire it without an unwarranted rejection. This probe does **not** imply the live client predicts walking feet.
* Test tolerances: virgin height within 0.01 mm; permanent tread remains within 3 mm of unload; elastic residual below 0.04 mm; between-peer canonical difference below 0.1 mm; packed versus displayed half-float difference below 0.3 mm. At least five contiguous physical nodes and a nonzero elastic stroke are mandatory.

This does not reproduce an individual player's disappearing footprint if the IK/controller never qualifies its contact, or if an installed build, actual terrain, GPU shader or weather differs. Do not deploy the test assembly.
