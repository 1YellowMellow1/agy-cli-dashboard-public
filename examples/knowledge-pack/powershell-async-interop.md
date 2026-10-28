# Community Knowledge Pack: PowerShell 5.1 & .NET Async Interop - ETS Exception-Swallowing & HttpClient Pooling

> **Battle-Tested AI Knowledge Pack for Google Antigravity CLI (`agy`) & AI Pair Programmers**
> 
> Curated patterns, bug workarounds, and undocumented framework edge cases.
> Free to use, adapt, and share under the MIT License.
>
> 💡 *How to use:* Copy this file into `~/.gemini/antigravity-cli/skills/knowledge-base/custom-knowledge/`
> or directly into your project's `.gemini/rules/` or `docs/knowledge.md` to equip your AI assistant with these solutions.

---
# Windows Performance Tuning & Process Priority Automation

- **Windows Energiesparplan auf Höchstleistung setzen**:
  ```powershell
  powercfg /setactive 8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c
  powercfg /s SCHEME_MIN
  ```
- **Prozesspriorität für GUI, CLI und Compilier-Prozesse anheben**:
  ```powershell
  Get-Process | Where-Object { $_.ProcessName -in @("Antigravity CLI Dashboard", "agy", "cargo", "rustc", "link") } | ForEach-Object {
      $_.PriorityClass = [System.Diagnostics.ProcessPriorityClass]::High
  }
  ```
- **Stumme 1-Klick Desktop-Verknüpfung via WScript.Shell**:
  ```powershell
  $WshShell = New-Object -ComObject WScript.Shell
  $Shortcut = $WshShell.CreateShortcut("$([Environment]::GetFolderPath('Desktop'))\AGY Performance Booster.lnk")
  $Shortcut.TargetPath = "powershell.exe"
  $Shortcut.Arguments = "-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File ""C:\Path\To\Script.ps1"""
  $Shortcut.WorkingDirectory = "C:\Path\To"
  $Shortcut.IconLocation = "%SystemRoot%\System32\shell32.dll, 238"
  $Shortcut.Save()
  ```
- **High-DPI & Dark-Mode Nativer WPF-Bestätigungsdialog (`PresentationFramework`)**:
  ```powershell
  Add-Type -AssemblyName PresentationCore, PresentationFramework, WindowsBase

  $wpfXml = @"
  <Window xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
          xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
          Title="AGY Performance Booster" Height="200" Width="400"
          WindowStyle="None" AllowsTransparency="True" Background="Transparent"
          WindowStartupLocation="CenterScreen" Topmost="True" ShowInTaskbar="True">
      <Border Background="#1E293B" BorderBrush="#3B82F6" BorderThickness="2" CornerRadius="14" Padding="20">
          <Grid>
              <Grid.RowDefinitions>
                  <RowDefinition Height="Auto"/>
                  <RowDefinition Height="Auto"/>
                  <RowDefinition Height="Auto"/>
                  <RowDefinition Height="*"/>
              </Grid.RowDefinitions>
              
              <TextBlock Grid.Row="0" Text="🚀 AGY Performance Booster" Foreground="#F8FAFC" FontSize="16" FontWeight="Bold" Margin="0,0,0,12"/>
              <TextBlock Grid.Row="1" Text="⚡ Energiesparplan: Höchstleistung" Foreground="#38BDF8" FontSize="13" Margin="0,0,0,6"/>
              <TextBlock Grid.Row="2" Text="🎯 Priorität: HOCH ($boostedCount Prozesse optimiert)" Foreground="#38BDF8" FontSize="13" Margin="0,0,0,16"/>
              
              <Button Name="OkBtn" Grid.Row="3" Content="OK" Width="110" Height="34" HorizontalAlignment="Right" VerticalAlignment="Bottom"
                      Background="#3B82F6" Foreground="#FFFFFF" FontSize="13" FontWeight="Bold" BorderThickness="0" Cursor="Hand"/>
          </Grid>
      </Border>
  </Window>
"@

  $reader = [System.Xml.XmlReader]::Create([System.IO.StringReader]::new($wpfXml))
  $window = [System.Windows.Markup.XamlReader]::Load($reader)
  $window.add_MouseLeftButtonDown({ $window.DragMove() })
  $okBtn = $window.FindName("OkBtn")
  if ($okBtn) { $okBtn.add_Click({ $window.Close() }) }

- **Windows Non-Admin Git-Installation (MinGit / PortableGit)**:
  ```powershell
  $target = "$env:LOCALAPPDATA\Programs\Git"
  $url = "https://github.com/git-for-windows/git/releases/download/v2.55.0.windows.3/MinGit-2.55.0.3-64-bit.zip"
  $zip = "$env:TEMP\MinGit.zip"
  Invoke-WebRequest -Uri $url -OutFile $zip
  Expand-Archive -Path $zip -DestinationPath $target -Force
  Remove-Item $zip -Force
  $userPath = [Environment]::GetEnvironmentVariable("Path", "User")
  if ($userPath -notlike "*Git\cmd*") {
      [Environment]::SetEnvironmentVariable("Path", "$userPath;$target\cmd", "User")
  }
  ```


## Update August 2026
* **Windows Dev Drive (ReFS):** Essenziell für 2026. Quellcode, Caches und Registrys müssen auf ein Dev Drive gelegt werden, um I/O-Latenz und Defender-Scans zu minimieren.
* **HAGS:** Hardware-Accelerated GPU Scheduling sollte in Windows 11 zwingend aktiviert werden.
* **Defender & VBS:** Build-Verzeichnisse als Defender-Ausnahme eintragen. Auf reinen Dev-Maschinen kann das Deaktivieren von VBS / Memory Integrity die Performance massiv steigern.
* **Stiller Windows-Konsolenhost (ConHost Delegation):** Um das kurzzeitige Aufblitzen von Terminalfenstern bei CLI-Tools zu verhindern, in `HKCU\Console\%%Startup` die Werte `DelegationConsole` und `DelegationTerminal` auf `{B23D10C0-E52E-411E-9D5B-C09FDF709C7D}` setzen. Zurücksetzen auf Standard erfolgt mit `{00000000-0000-0000-0000-000000000000}`.

## Update September 2026
* **NTFS Cold-Cache vs. Standby-RAM I/O Skalierung**: Das synchrone oder sequentielle Durchsuchen von Hunderten kleiner Dateien (z. B. 500+ `transcript.jsonl` Dateien in tief verschachtelten Verzeichnissen) führt bei kaltem Windows-Dateisystem-Cache (nach Neustart oder hohem RAM-Druck) zu extremen Latenzen (15–30+ Sekunden), während ein warmer Standby-RAM-Cache dieselbe Abfrage in < 1 Sekunde beantwortet.
  * **Lösung**: Persistenter Metadaten-Delta-Cache (Speichern von `LastWriteTimeUtc.Ticks` und Dateilänge in einer kompakten JSON-Datei), kombiniert mit parallelem Delta-Scanning (`Parallel.ForEachAsync`) und Single-Pass Streaming Parsing. Dadurch sinken Kaltstart-Latenzen deterministisch von >15s auf unter 200 ms.

## Update Oktober 2026
* **PowerShell 5.1 & .NET Async Interop & Subprozess-Vermeidung**:
  * *Subprozess-Overhead*: Das Starten lokaler Helfer via `& powershell.exe -NoProfile -File ...` erzeugt auf Windows 600–800 ms Prozessinitialisierung. Lokale RPC-Endpunkte (z. B. HTTP Port 9223) sollten immer direkt per `HttpClient` angesprochen werden (~50 ms).
  * *Parallele Async-Tasks*: Web- und API-Requests parallel mit `Add-Type -AssemblyName System.Net.Http`, `HttpClient` und `[System.Threading.Tasks.Task]::WaitAll($tasks, timeoutMs)` abwickeln (10x Tempo-Steigerung).
  * *ETS Exception-Swallowing*: In PowerShell 5.1 fängt das Extended Type System Exceptions beim Getter `.Result` ab und liefert `$null`. Stattdessen immer `$task.GetAwaiter().GetResult()` nutzen, um echte Exceptions sauber in `catch`-Blöcken zu fangen.

- **Win32 Layered Overlay (`WS_EX_LAYERED`) Topmost Reassertion & DWM Cursor Invalidation**: Calling `SetWindowPos(HWND_TOPMOST, ..., SWP_SHOWWINDOW)` periodically on visible layered click-through windows (`WS_EX_LAYERED | WS_EX_TRANSPARENT | WS_EX_NOACTIVATE`) or calling `SetWindowLongW` unconditionally causes Windows DWM to periodically reset the thread cursor visibility state (`CURSOR_SHOWING` in `GetCursorInfo`). 3D games with background cursor watchdogs (which hide the OS cursor during gameplay) catch this as a cursor leak and fight to hide it again, causing repeated cursor flicker loops (e.g. 60+ `CURSOR_HEALED` cycles). Fix: Never pass `SWP_SHOWWINDOW` when the window is already visible (`user32.IsWindowVisible()`), check `style != target` before calling `SetWindowLongW`, and remove redundant style applications from periodic polling loops.

- **Win32 Layered Overlay (`WS_EX_LAYERED`) & `PrintWindow` Stutter over Vulkan/DX12 Swapchains**: Calling `SetWindowPos(HWND_TOPMOST)` at high frequency (< 500ms) on transparent layered windows or executing background `PrintWindow` GDI captures while an input overlay holds keyboard focus forces DWM composition sync spikes and noticeable frame stutter in underlying 3D engines. Always throttle topmost reassertion to >= 2.5s, pause background GDI/OCR polling while modal input bars are active, and gate expensive OCR menu checks lazily behind fast pixel/ROI heuristics (~0.2ms NumPy slice).


## 4K UHD Screen-OCR Optimization via NumPy Glyph-Edge Band Cropping (`RapidOCR` `use_det=False`)
- **Problem:** Running `RapidOCR` with full text detection (`use_det=True`, DBNet) on large 4K (3840x2160) window crops takes `1,400–1,600 ms` per CPU invocation, stalling real-time polling loops. Furthermore, simple color thresholds (`int16` channel casting) trigger false-positive OCR calls on bright background skies or UI textures.
- **Solution:**
  1. Keep color channel comparisons strictly in native `np.uint8` (`roi[:, :, c] > threshold`).
  2. Compute horizontal glyph-stroke transitions via bitwise XOR on the binary color mask: `edges = text_mask[:, 1:] ^ text_mask[:, :-1]`.
  3. Filter for scanlines with high edge density (`np.count_nonzero(edges, axis=1) >= 10`) and bounded pixel fill (`< 45%` of ROI width) to reject solid bright regions.
  4. Group contiguous active scanlines (`np.diff(idx) > 6`) into tight single-line bounding boxes (`height <= 48 px`), downsample oversized bands by `crop[::2, ::2]`, and pass each line crop directly to the recognition model with `ocr_engine(crop, use_det=False, use_cls=False)`.
- **Impact:** Reduces empty/background frame checks to `~4 ms` (`0 ms` OCR) and active text recognition from `~1,540 ms` to `~55 ms` per line (`~25x` speedup on 4K displays).

## Win32 Process Handle Caching, 64-Bit GDI `HGDI_ERROR`, and Hardware ScanCode Injection
- **Persistent Process Handle Caching (`SYNCHRONIZE | PROCESS_QUERY_LIMITED_INFORMATION`):**
  - Polling a target process lifecycle at high UI frequencies (e.g., every 45 ms) by calling `OpenProcess` -> `GetExitCodeProcess` -> `CloseHandle` on every tick generates ~80,000 kernel handle transitions per hour.
  - Open a single persistent handle via `kernel32.OpenProcess(0x00100000 | 0x1000, False, pid)` once and query `WaitForSingleObject(handle, 0)` + `GetExitCodeProcess(handle, byref(code))` on subsequent ticks, closing the handle only when the target process exits or the watcher shuts down.
- **64-Bit `gdi32.SelectObject` Error Sentinel (`HGDI_ERROR`):**
  - On 64-bit Windows with `restype = ctypes.c_void_p`, `gdi32.SelectObject` returns `0xFFFFFFFFFFFFFFFF` (or `0xFFFFFFFF` / `-1`) on failure (`HGDI_ERROR`), not `0` (`NULL`). Always check `old_bmp not in (None, 0, -1, 0xFFFFFFFF, 0xFFFFFFFFFFFFFFFF)` before restoring `SelectObject(mem_dc, old_bmp)`.
- **Hardware ScanCodes for `keybd_event` in 3D Engines:**
  - Passing `bScan = 0` to `user32.keybd_event(vk, 0, flags, 0)` can cause dropped keys in DirectInput/RawInput applications. Resolve the hardware scan code dynamically via `scan = user32.MapVirtualKeyW(vk, 0)` (`MAPVK_VK_TO_VSC`) and pass `scan` to both key-down and key-up events.


## Stutter-Free Vulkan UI/Video Rendering During Heavy Background Threading (Windows / C++)
- **Problem:** When background worker threads (e.g., asset parsing, BVH construction, mesh compilation) saturate all CPU cores and the Vulkan transfer queue at `THREAD_PRIORITY_NORMAL`, an animated loading screen on the main render thread stutters even with memory-mapped I/O due to: (1) premature frame drops when a short fence timeout (`fence.wait(8)` ms) expires during concurrent GPU transfer batches, (2) OS scheduler starvation of a `THREAD_PRIORITY_BELOW_NORMAL` video preloader when a general worker pool runs at `THREAD_PRIORITY_NORMAL` across all logical cores, (3) slow-motion drift when a strict 1-frame-per-tick cap discards elapsed time during I/O hitches, and (4) 15.6 ms Win32 default timer quantization jitter in `Sleep()`.
- **Solution:**
  1. *Unthrottled Lookahead Preloading (`THREAD_PRIORITY_NORMAL`):* Run the video uploader at `THREAD_PRIORITY_NORMAL` without artificial `sleep_for` delays, synchronously pre-warm the first 6 frames, and prioritize an 8-frame lookahead window ahead of the active playhead.
  2. *Bounded Catch-Up Delta Accumulator:* Accumulate frame deltas up to `3.5 * interval` and advance in a bounded loop (`while (accum >= interval && steps < 3)`) so short CPU/GPU hitches smoothly skip 1–2 intermediate frames to preserve real-time cadence without slow-motion lag.
  3. *Full-Cadence Fence Tolerance & Worker Pool Throttling:* Use a fence timeout matching the video frame period (`fence.wait(42)` ms for 24 FPS) while boosting the render thread to `THREAD_PRIORITY_ABOVE_NORMAL`. Dynamically lower worker-pool threads to `THREAD_PRIORITY_BELOW_NORMAL` via `GetCurrentThread()` and reserve 2 CPU cores (`maxThreads - 2`) during loading.
  4. *1-ms Multimedia Timer Resolution:* Dynamically invoke `timeBeginPeriod(1)` / `timeEndPeriod(1)` via `winmm.dll` to eliminate 15.6 ms sleep quantization jitter.
  5. *Pre-Warmed Video Containers (up to 240 frames / ~380 MB in 1440p):* Pre-warming up to 240 video frames synchronously into VRAM during screen transition (~180-220 ms) eliminates 100% of runtime PCIe bus contention, allowing full-length 1440p video loops to render without hitching while concurrent 3D world loading saturates the transfer queue.
