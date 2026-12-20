# Synology NAS Coordinator Setup (Internal LAN Only)

1. In Synology **Container Manager > Project > Create**, paste [docker-compose.yml](docker-compose.yml) (and copy `.env.example` to `.env` if customizing paths/UID).
2. `network_mode: host` allows the lightweight **UDP beacon (`8097/udp`)** to announce the coordinator on your LAN so PC workers auto-discover it without manual configuration.
3. By default, `DVR_ALLOW_LOCAL_ENCODE=false` keeps the NAS as a lightweight coordinator/UI while external PC workers handle encoding (you can toggle this in the **Re-encode queue** UI).
4. Start an external worker on any powerful PC on the same LAN (with the NAS video share mounted/reachable):
   ```powershell
   DuplicateVideoRemover.Worker.exe --data C:\DVR --token <token-from-/data/.token> --concurrency 4
   ```
   *(If the PC is on a different subnet/VLAN, pass `--server http://<nas-ip>:8095` explicitly.)*
5. Ensure `pathmapping.json` in `C:\DVR` maps `\\nas\video\` <-> `/videos/video/`.
