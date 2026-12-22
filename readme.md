## DuplicateVideoRemover - Video Duplicate Finder 

.NET 10 program for Windows and Linux, with a desktop app, a web app and a command-line version, that will locate:
1. Video duplicates
2. Invalid video files 
3. Videos at or under a specified length (2 sec by default)
4. Generate a HTML report `./output/report.html` of all videofiles that are invalid or duplicates
5. Generate a script `./output/delete_all_dupes.ps1` (Windows PowerShell) or `./output/delete_all_dupes.sh` (Linux) with delete commands for all invalid and duplicate videos 
4. Is able to generate a complete HTML index `./output/reportIndex.html` of all videofiles with full path and 3 screenshots pr. video.

Review the report before running the delete script, the algorithms are about 99.99% accurate - so 1-2 in each 10000 videos will likely be a false positive.   

All settings are located in: `./settings.json`  - run the program once to create this file.  

### Three ways to use it
All three use the same engine and the same data folder (`settings.json`, `pathmapping.json`, `deepdupes.db`, `_screens`), so you can switch between them.

| | What it is | Start it |
|---|---|---|
| **Desktop app** | Window app for Windows and Linux | `dotnet run --project apps/Desktop -- --data <data folder>` |
| **Web app** | Runs on the computer with the videos (also a Linux server or NAS without a screen); use it from any browser | `dotnet run --project apps/Web -- --data <data folder>` |
| **Command line** | The original program: scans and writes a report and a delete script | `cd <data folder>` then `dotnet run --project <repo>/apps/Cli` |

Requires .NET 10 (or higher) https://dotnet.microsoft.com/download.  
On Linux, also install FFmpeg (`sudo apt install ffmpeg`). If it is installed, it's used instead of downloading a copy.

**The desktop and web apps** have these screens:
* **Settings** - folders to scan, folders to skip, folders whose copies are preferred, the Windows and Linux path pairs (with a "try a path" box), and the match rules as sliders. "Review false positives" lists the pairs marked as "False positive" (with where the videos are now) and lets you remove a mark again.
* **Scan** - the folders to scan as tags and the number of skip rules, then progress in two parts, each with its own bar and time left: A) finding the files - measured against how many files the last scan of the same folders found (on the first scan the total is unknown, so the bar just moves), and B) processing - once all files are known, the new ones are read and everything is compared. The time left for reading comes from earlier scans until the current one has read a few videos. A scan can be stopped; what was read is kept.
* **Review** - each group of copies with 3 screenshots per video, and a folder list starting with "All folders". Tick the files to delete (the copy marked Keep is the one left; ticking it keeps another copy instead), use Select all duplicates or select none, or pick a folder and "Select all duplicates in this folder". Files picked for removal are crossed out, and the size selected for deleting is shown at the bottom. The play button next to the screenshots opens a video in the default player (desktop) or in a player in the browser (web; browsers play mp4, webm and mov, not every format). Delete with one button (after a confirmation); a progress bar follows the deleting, and files that could not be deleted are listed with the reason. A group always keeps at least one copy.
* **All files** - every video the last scan found (it opens the file list the scan saved - nothing is scanned, so it works right after starting the app; "Show all files from …" on the Scan screen goes there too), with its screenshots at full size, play, "Exclude folder", "Copy path" and "Delete". Search the paths with words: `vacation lisbon 2026 -ocean` shows paths that contain the first three words but not "ocean" (not case sensitive; `"two words"` is a phrase). Fast with 60,000+ files.
* **False positive** - between two matched copies is a "False positive" button. When they only look alike, it takes the copy below the button out of its group and remembers the pair in `falsepositives.json` next to the database. Videos are recognised by their content (size, length and screenshot hashes), not their path, so the mark still applies after files are moved or renamed and scanned again.

**Re-encoding:** the **Re-encode planning** screen lists the videos that aren't duplicates or broken, highest average bitrate first (those shrink the most). Pick videos (or "Select top 20") and press "Create encoding script" to get `output/encode_selected.ps1` (Windows) or `.sh` (Linux) with one FFmpeg command per video. The new files are saved next to the originals with a name ending like `_1080p_x265`; the originals are not changed. Nothing is encoded until you run the script. Only files the last scan found on disk are listed (the database also remembers moved and missing files - see [TECHNICAL.md](TECHNICAL.md)), and picked files are checked again when the script is made. Each video has "Exclude folder" (hides that folder until "Unhide folders"), "Copy path" and "Delete" (after a confirmation).

**Encoding in the app:** by default the Re-encode planning screen does not make a script: the main button says **Add to queue**, and the picked videos are encoded for you with FFmpeg, one at a time, on the computer that runs the program (on a server, that is the server). Use the choice next to the button to create a script instead, for one batch; the default for that choice is set under **Settings > Re-encoding > When you pick videos to re-encode**.

The **Re-encode queue** screen (a menu item of its own, with the number of videos waiting) shows the whole queue: overall progress with time left and the space saved so far, the video being encoded now (percent, speed, frames per second, size so far, time left), the videos waiting (with "Remove"), the finished ones (new size, saved space, "Try again" for failures and skipped videos), a log of what FFmpeg said, and the buttons **Start**, **Stop** and **Skip this video**. You can keep adding videos on the Re-encode planning screen while it runs: they join the end of the queue, and videos in the queue are greyed out in the list (tick "Hide videos in the queue" to hide them). The queue is saved in `output/encodequeue.json` and survives a restart: the desktop app waits for you to press Start, the web app carries on by itself. Each video is written to a `.part` file next to the original and only gets its real name when FFmpeg has finished, so stopping, closing the program or a crash never leaves half a video with a real name. Originals are never changed or deleted by the encoder itself. Settings are remembered per video when it is queued, so changing them later does not change what is already waiting. **Compact view** (a switch at the top right of the screen) turns the lists into tables without any pictures, with the play and delete icons in the column of the file they belong to; the video being encoded then has a slim card, still with its progress bar. The **Waiting** and **Finished** lists can each be collapsed by clicking their header.

**A new file that is there already:** when the new file of a queued video exists (an earlier run made it), it is not just skipped. It is checked the way the scan checks a video - its length is read and pictures are made at 25%, 50% and 75% (the scan's points), plus one from the last seconds, because a file that was cut off can still say it has its full length. The Re-encode queue screen then shows the original's pictures and the new file's pictures side by side, with the result:
* **Already encoded** (the check passed): the original can be reviewed and removed. Each set of pictures has a round **play** button and a red **delete** icon beside it, and what the job saved is shown to the right. The delete icon beside the original's pictures deletes the original, the one beside the new file's pictures deletes the new file (then the video can be planned again). The two copies are handled on their own: a deleted one is greyed out (marked "deleted") and loses its buttons, the other keeps its play and delete buttons, and the dialog says so when it is the last copy. Videos waiting in the queue have a play button too. Delete asks first and moves the file to the **Recycle Bin** (the checkbox **Confirm before deleting** at the bottom right of the screen is on by default; switch it off and deleting and replacing happen at once, also where nothing can be restored, such as a network share. It is on again the next time the program starts) (trash on Linux). A network share (`\\nas\...`) and most USB drives have no Recycle Bin, so there the dialog says it deletes permanently. Deleting the original is only offered when the check passed (or once the new file is gone), and it is one video at a time, there is no delete-all.
* **Incomplete** (unreadable, too short, or a picture that cannot be made): the new file is left alone until you press **Replace and encode again...**, which asks, moves that file to the Recycle Bin and queues the video again.
Videos encoded now get the same check, so **Delete original...** works for them too. Videos that have a good new file are greyed out in the Re-encode list, and a video whose original was deleted leaves the list.


How it encodes is set under **Settings > Re-encoding**, each with a recommended default:

| Setting | Choices | Default |
|---|---|---|
| Video format | H.265 (x265), H.264 (x264) | H.265 |
| Resolution | 720p, 1080p, 1440p (never enlarged, aspect ratio kept) | 1080p |
| Quality (CRF slider, right = better) | x265 16-34, x264 14-32 | x265: 22, x264: 20 (looks like the original) |
| Speed | very fast ... slower | medium |
| Sound | keep original, AAC 160 kbps | keep original |
| File type | MP4, MKV | MP4 |
| Apple devices (H.265 in MP4) | on/off | on |
| Name ending | any text | automatic, e.g. `_1080p_x265` |
| Never overwrite existing files | on/off | on |
| Leave out | file types, videos of N seconds or shorter | .mpg .mpeg .wmv, 2 s |
| Extra video filter (advanced) | FFmpeg filter, e.g. `yadif` | none |
| When you pick videos | encode here (queue), or create a script | encode here |

These are stored as `encodeSettings` in `settings.json` (older files with `scale`, `compressionLevelcrf` and `compressionPreset` are converted). When that section exists, the command-line version also writes `output/encoding-template.ps1`/`.sh` with every video, highest bitrate first.

**Web app options**
* `--data <folder>` - the data folder (default: the current folder)
* `--urls http://0.0.0.0:5077` - listen on the network (default: this computer only, http://127.0.0.1:5077)
* `--token <secret>` - needed to open the page when listening on the network. If you leave it out, one is made up and printed with the address.
* `--no-browser` - don't open a browser

**Desktop app data folder:** `--data <folder>`, otherwise the current folder if it has a `settings.json`, otherwise the user's app data folder.

**A self-contained desktop app (one file, no .NET needed):**

Windows:   
```cmd
dotnet publish apps\Desktop -r win-x64 -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true --self-contained true /p:DebugType=None /p:DebugSymbols=false
```

Linux x64
```cmd
dotnet publish apps\Desktop -r linux-x64 -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true --self-contained true /p:DebugType=None /p:DebugSymbols=false
```


For other OS change 

This makes `publish\DuplicateVideoRemover.Desktop.exe` (about 210 MB: the .NET runtime is inside). Copy that one file to any Windows computer and start it - nothing has to be installed. Leave out `-p:IncludeNativeLibrariesForSelfExtract=true` and the exe is smaller, but the DLLs published next to it (SQLite and Skia) must stay in the same folder. The first start is a little slower, because the exe unpacks its native libraries to a temporary folder.
* **Linux:** use `-r linux-x64` (the output file has no `.exe`). **Web app / command line:** use `apps/Web` or `apps/Cli` instead of `apps/Desktop`.
* **Write `-p:`, not `/p:`:** it works in every shell (Git Bash turns `/p:...` into a path).
* **First run:** the exe makes its own data folder (`settings.json`, the database and the screenshots; `--data <folder>` to choose one), and downloads FFmpeg the first time it is needed, so that needs internet once.

### Running in Docker (for example on a Synology NAS)
The web app comes as a Docker image, with FFmpeg and the command-line version included.

1. Create a folder for the data, e.g. `/volume1/docker/duplicate-video-remover`.
2. Copy `docker-compose.yml` from this repository, change the video folders and the `user` line
   (your NAS user's id - over SSH: `id <user>`), and create a project with it in Synology's Container Manager
   (or run `docker compose up -d`).
3. Open `http://<nas>:8095/?token=<token>`. The token is in the container log and in `/data/.token`
   (set your own with `DVR_TOKEN`, or `DVR_TOKEN=off` on a network you trust).
4. In Settings, add the folders under `/videos` (e.g. `/videos/video`) and start a scan.

| Container path | What |
|---|---|
| `/data` | settings, database, screenshots, results. Map it to a folder on the NAS (or a named volume). |
| `/videos` | your video folders, mounted below it. Must be writable to delete duplicates. |

* Port: the web app listens on 8080 in the container; map it to any free port on the NAS (`8095:8080`).
* Command line inside the container: `docker exec duplicate-video-remover dvr-cli` (also `dvr-cli clean`, `dvr-cli index`).
* Build the image yourself: `docker build -t duplicate-video-remover .` (works for amd64 and arm64 NAS models).
  `.github/workflows/docker.yml` builds and publishes it to `ghcr.io/stephanthierry/duplicatevideoremover`
  on every push to master.

### Settings and database in separate folders
Every version takes two folders:
* `--data <folder>` (or `DVR_DATA`): settings, path mappings and output.
* `--db <folder>` (or `DVR_DB`): the database (`deepdupes.db`), the screenshots (`_screens`) and the scan history.
  Defaults to the data folder.

That way the container and the desktop or command-line version on a PC can use **the same database**
while each keeps its own settings - for example the container scans every night, and you review on your PC:

```
DuplicateVideoRemover.Desktop --data C:\DVR --db \\nas\docker\duplicate-video-remover
```

Add the path pairs (e.g. `\\nas\video\` and `/videos/video/`) under "Windows and Linux paths" in both, so the
same video has the same path in the database.

Only one scan runs per database at a time: a scan leaves a `scan.lock` file next to the database, and other
programs wait with their scan until it is gone (a lock left by a crash expires after 2 minutes). Reviewing and
deleting files works while a scan runs elsewhere. The database uses SQLite's classic journal mode, which
works over a network share; keep it on the NAS's own disk and let the PC reach it through the share.

### Command line
Run the command-line version from the data folder.  
`dotnet run --project apps/Cli` (On first run it creates the database, downloads Ffmpeg, creates the settings file and then exits the program)   
Edit `settings.json`  
* Set `contentFolders` to the folders you want to index - notice, on windows backslashes must be double  
  so `d:\user\videos` must be written `d:\\user\\videos` - if not, the JSON is not invalid.   
* Set `minVideoLength` - default 3 sec. It will add all videos that are 2 sec or less in duration to the delete-list.    

Now you can re-start the program:   
`dotnet run --project apps/Cli` 

### Running the scripts
On Windows the scripts in `./output` are PowerShell scripts (`.ps1`). Unlike `.bat` files they work with network paths that aren't mapped to a drive letter (`\\nas\video\...`), and with file names containing `%`, `[ ]`, `'` or `æøå`. Windows blocks scripts by default, so run them like this:

```powershell
powershell -ExecutionPolicy Bypass -File .\output\delete_all_dupes.ps1
```

### Running on Linux and sharing the database with Windows
The program runs the same way on Linux. The scripts in `./output` are then `.sh` files: run them with `./output/delete_all_dupes.sh`.  

To use the same database (`deepdupes.db` and the `_screens` folder) from both Windows and Linux, tell the program how your drives map to each other in `pathmapping.json` (created next to `settings.json` on first run):

```json
{
  "mappings": [
    { "windows": "L:\\", "linux": "/mnt/architecture/" },
    { "windows": "\\\\nas.protek.dk\\video\\", "linux": "/mnt/video/" }
  ]
}
```

* Paths are stored in the database in Windows form, and converted to Linux paths when the program runs on Linux (and back when it saves).  
* Paths in `settings.json` can be written in either form, so one `settings.json` works on both systems.  
* The Linux side must be a mounted folder (e.g. a CIFS mount in `/etc/fstab`). Network locations like `smb://nas/share` from a file manager can't be used directly; use the mount point instead (with GNOME/GVFS that's under `/run/user/<uid>/gvfs/`).  
* An existing Windows database works on Linux as-is once the mappings are in place.  
* Under each pair, Settings checks the pair against the database: it takes up to 10 stored paths from the other system's side, translates them with the pair and checks that the files are there (e.g. "10 of 10 files found").  

**Other names for the same place (synonyms)**  
A drive letter and the network path it points to are two names for the same folder, e.g. `L:\` and `\\nas\video\`. Add them under "Other names for the same place" in Settings, or in `pathmapping.json`:

```json
"synonyms": [ { "main": "\\\\nas\\video\\", "alias": "L:\\" } ]
```

* The main name (best: the network path, it works on every computer) is what the database uses. Paths under the alias are read and stored as the main name, so a workstation using `L:` and one using `\\nas\video` share the same database entries.
* On a computer that can't reach the main name but can reach the alias, the alias is used there.
* Settings shows how many videos in the database still use the alias and checks a sample of them under the main name. "Update paths" then rewrites them to the main name once; videos stored under both names become one entry.

### Start worker (external encoding over LAN / SMB)
When starting a new session, you can simply ask **"Start worker"** to bring up the headless encode worker (`apps/Worker`) and register this machine with the NAS coordinator (`http://nas.protek.dk:8095`). Internal LAN coordination requires no token or key.

**1. Docker on the LLM server (direct SMB2/3, no host mount required)**  
Ensure `deploy/llm-server/.env` exists (gitignored):

```dotenv
DVR_SERVER=http://nas.protek.dk:8095
DVR_WORKER_NAME=llm-server
DVR_CONCURRENCY=1
DVR_SMB_HOST=nas.protek.dk
DVR_SMB_SHARE=video
DVR_SMB_USER=<smb-user>
DVR_SMB_PASS=<smb-pass>
DVR_SMB_PREFIX=/videos,/volume1/video
```

* Use `DVR_CONCURRENCY=1` for CPU encoding (`libx265` / `libx264`), or `2` for GPU encoding (`hevc_nvenc` / `h264_nvenc`).
* Start / rebuild the worker:

```bash
docker compose -f deploy/llm-server/docker-compose.yml up -d --build
```

**1b. Streaming SMB access on Linux with `cifs-utils` + `autofs` (Synology NAS uses `vers=2.0`)**  
To let `ffmpeg` stream/seek directly over the kernel CIFS mount (skipping the `SmbFileTransport` full-file download/upload fallback) for **any** share under `\\nas.protek.dk\*`:

```bash
sudo apt-get update && sudo apt-get install -y cifs-utils autofs
sudo mkdir -p /etc/samba /etc/auto.master.d /mnt/nas

sudo tee /etc/samba/nas.creds >/dev/null <<'EOF'
username=<NAS_SMB_USER>
password=<NAS_SMB_PASS>
EOF
sudo chmod 600 /etc/samba/nas.creds

sudo tee /etc/auto.master.d/nas.autofs >/dev/null <<'EOF'
/mnt/nas  /etc/auto.nas  --timeout=300 --ghost
EOF

# Note: Synology NAS requires vers=2.0 here (vers=3.0/3.1.1/2.1 fail with mount error 95: Dialect not supported)
# uid=1654,gid=1654 matches the container's `app` user so ffmpeg can read and write directly.
sudo tee /etc/auto.nas >/dev/null <<'EOF'
#!/bin/sh
echo "-fstype=cifs,credentials=/etc/samba/nas.creds,vers=2.0,uid=1654,gid=1654,file_mode=0664,dir_mode=0775 ://nas.protek.dk/$1"
EOF
sudo chmod +x /etc/auto.nas
sudo systemctl restart autofs
```

In `deploy/llm-server/docker-compose.yml`, bind-mount the plain parent directory `/mnt:/mnt:rslave` (not the `autofs` root `/mnt/nas` directly, so host `autofs` restarts propagate cleanly into the running container), and add one prefix rule to `/data/pathmapping.json` inside the worker volume:

```json
{
  "mappings": [
    { "windows": "\\\\nas.protek.dk\\", "linux": "/mnt/nas/" }
  ],
  "synonyms": []
}
```

Verify inside the container:

```bash
docker exec duplicate-video-remover-worker ls /mnt/nas/toshiba
```

**2. Standalone on a workstation (Windows / Linux / macOS, e.g. `msi`)**  
To have a Desktop PC also accept 1 encode job in parallel alongside the Desktop UI:

```bash
dotnet run --project apps/Worker -- --name msi --concurrency 1 --server http://nas.protek.dk:8095
```

* Omit `--server` on the same LAN subnet to auto-discover the coordinator via UDP beacon (`8097`).
* Supported flags / environment variables:
  * `--name` / `DVR_WORKER_NAME` (default: machine hostname)
  * `--concurrency` / `DVR_CONCURRENCY` (1–32, default: `2`)
  * `--server` / `DVR_SERVER` (coordinator URL)
  * `--beacon-port` / `DVR_BEACON_PORT` (default: `8097`)
  * `--ffmpeg` / `DVR_FFMPEG` (default: `ffmpeg`)
  * `DVR_SMB_HOST`, `DVR_SMB_SHARE`, `DVR_SMB_USER`, `DVR_SMB_PASS`, `DVR_SMB_DOMAIN`, `DVR_SMB_PREFIX` (direct SMB2/3 file transport; downloads source to temp, encodes and verifies locally, uploads result atomically via `.dvrpart` rename)

**3. Verify registration**

```bash
curl -s http://nas.protek.dk:8095/api/workers
docker logs --tail 20 duplicate-video-remover-worker
```

**4. NAS coordinator (`deploy/synology/docker-compose.yml`)**  
Runs as coordinator-only (`DVR_ALLOW_LOCAL_ENCODE=false`, `network_mode: host`, port `8095`, UDP beacon `8097`). After uploading `duplicatevideoremover-image.tar` to `\\nas.protek.dk\software\Docker\`, redeploy via `ProtekDeploy` (`POST http://nas.protek.dk:9000/deploy` with `{"tar":"duplicatevideoremover-image.tar","project":"duplicatevideoremover"}`).

### How it works
1. The program first indexes all video-files in the folders specified in "contentFolders" in settings.json and reads the video metadata (size and duration) and 3 screenshots are made at 25%, 50% and 75%.
The screenshots are saved in the `_screens`-folder and the metadate is saved in a SQLite DB. This means you can stop the program at any time, it will resume where it left off within a few seconds or minutes, depending on the hardware and the amount of files in the indexed folders.  It will remember each file it indexes on the path so you have to delete the .db file to reset the program to zero. If you do, you must also delete the content of the "_screens" folder, since it will no longer match the indexes of a new database.

It's recommneded to place the program on an SSD disk since it executes a lot of local read/write operations to update the db and read/write the screenshots. Free space on the drive must be aprox. 260 Kb pr video, so if you plan on running the program om a NAS with 43.000 videos, make sure your SSD has more than 10 GB of free space.   

2. After the indexing process is over, checksums are calculated, compared and a delete script (`.ps1` on Windows, `.sh` on Linux) and an HTML report is made in the `./output` folder. The report groups each original with its duplicates, shows broken or short videos separately, and can be filtered by path.  

**Cleaning the database and screenshots**  
After running the program for a number of days (or months) you may have a lot of references in the database and screenshots in the `_screens` folder that are nolonger present, either because they have been deleted or moved. You can clean up thoes entried and files by running the application with the `clean` parameter.  
Like so: `dotnet run --project apps/Cli -- clean`  
Both entries in the db and screenshors stored in the file system that don't match with a file currently found in the filessystem will be permanemtly deleted, so make sure you have access to all drive sources when you run the cleanup.  

**Making a full index report**  
If you need a complete index of all videos, you can generate a full index report.  
Like so: `dotnet run --project apps/Cli -- index`  
A HTML report `indexReport.html` is made in the `.\output` folder. 

**Dependencies**  
Xabe.FFmpeg - at the moment running on a custom build located in the `/components`-folder. After pending pull request will switch back to package (master).  
FFmpeg (Latest version is automatically downloaded on first run)  
