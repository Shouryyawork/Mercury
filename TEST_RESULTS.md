# Mercury Full and Lite verification

Measured on the Windows 11 x64 development laptop with about 16 GB of RAM and an NVIDIA RTX 4050 Laptop GPU with 6 GB of VRAM. The comparison uses the 3.1.0.12 release layout and isolated layouts for Full Copilot 3.1.0.13 and Lite Universal 3.1.0.16. The checks use synthetic workspaces and sample the same application states.

## Resource measurements

Private working set is physical memory resident exclusively for a process. Private commit also counts private memory committed by Windows that may be paged out. Total working set includes mapped and shared pages, so summing it across WPF processes can count those pages twice.

| Metric | Mercury 3.1.0.12 | Full | Lite |
| --- | ---: | ---: | ---: |
| Search standby private working set | 51.32 MiB | 48.11 MiB | 47.98 MiB |
| Search standby private commit | 82.24 MiB | 77.41 MiB | 77.23 MiB |
| Search standby total working set | 146.07 MiB | 135.05 MiB | 134.80 MiB |
| Search active private working set | 114.30 MiB | 110.62 MiB | 83.71 MiB |
| Search active private commit | 143.04 MiB | 137.54 MiB | 110.36 MiB |
| Desktop library private working set | 72.84 MiB | 72.97 MiB | 72.28 MiB |
| Desktop note private working set | 108.42 MiB | 108.91 MiB | 108.00 MiB |
| Desktop note private commit | 135.12 MiB | 135.73 MiB | 134.53 MiB |
| Search after the active UI sequence, private working set | 222.12 MiB | 206.06 MiB | 213.44 MiB |
| Search standby CPU time per 2.5 s sample | 0 ms | 0 ms | 0 ms |
| Search CPU time per 2.5 s sample after the active UI sequence | 187.5 ms | 0 ms | 109.4 ms |
| Active Search GPU, sampled busiest engine | 7% | 11% | 6% |
| Signed installer size, Copilot variant | 146.59 MiB | 146.59 MiB | 68.58 MiB |
| Uncompressed package payload | 281.47 MiB | 281.94 MiB | 166.83 MiB |

Search standby private working set dropped by 3.21 MiB (6.3%) in Full and 3.34 MiB (6.5%) in Lite. Its private commit dropped by 4.83 MiB (5.9%) and 5.01 MiB (6.1%). Lite cuts the installer by 78.01 MiB (53.2%) and the uncompressed payload by 114.64 MiB (40.7%). Full's installed folder measured 281.93 MiB. Desktop memory was essentially flat. WPF and Shell allocations after scrolling, clipboard use and glass rendering remain the main Search memory bottleneck. The combined Search and Desktop active memory target remains out of reach in these samples.

## Search responsiveness

| Release comparison | Mercury 3.1.0.12 | Full | Lite |
| --- | ---: | ---: | ---: |
| Cold process launch to visible window, median of 3 | 491.90 ms | 491.59 ms | 491.05 ms |
| Warm activation message to visible window, median of 9 | 16.00 ms | 17.08 ms | 30.61 ms |
| Warm activation message to visible window, maximum | 46.68 ms | 47.31 ms | 32.78 ms |
| First global hotkey after standby, visible window | 46.67 ms | 44.78 ms | 78.30 ms |
| Warm global hotkey to visible window, median / maximum of 7 | 46.78 / 47.52 ms | 46.58 / 47.76 ms | 47.44 / 47.88 ms |
| Warm global hotkey to input focus, median / maximum of 7 | 49.73 / 52.15 ms | 49.22 / 50.78 ms | 50.19 / 52.32 ms |
| Mail query to first matching UI result | 112.18 ms | 92.58 ms | 85.06 ms |
| Clipboard mode to populated UI | 130.02 ms | 126.81 ms | 220.37 ms |

The Search overlay, Escape, configured global shortcut, active keyboard focus, app results and clipboard list were exercised through Windows UI Automation. The original app displays a WPF tooltip reading “Close Search (Esc)” when Search opens under the pointer. The new build retained input focus in the same test and the tooltip was absent. The shortcut remains an accessibility accelerator. The device owner confirmed that the physical Copilot key opens the installed Search directly. Lite's first hotkey and clipboard results were slower in the final run. Its clipboard load was 117.62 ms in an earlier candidate run. These clipboard and query samples are single observations.

## Full GPU inference

An isolated Ollama server answered a synthetic workspace question with a source citation on the RTX 4050. The single cold request elapsed 5.73 s on the baseline and 4.09 s on Full. Ollama reported 2,526 MiB of model VRAM on the baseline and 3,209 MiB on Full. These are single-run observed allocations. Full released its broker, managed server and model within the 55-second observation window. The baseline still had one resident model and a running server after the same interval. User-managed Ollama processes remain outside Mercury's ownership. The installed broker also answered a separate synthetic grounding test using 2,526 MiB of model VRAM with the already-running server.

The application retains the existing standalone Parakeet and Granite workers and the existing CPU embedding path. The Qwen request now requires GPU offload before Mercury submits the prompt.

## Installation and operating limits

The four signed local MSIX packages use the existing package family. Their manifests and payloads were inspected. Both Lite packages omit the intelligence assembly, model workers, inference libraries and AI dependency entries. A disposable MSIX identity switched Full → Lite → Full and was uninstalled. Synthetic workspace hashes survived each step. Both packages launched Desktop through the Windows Shell. Portable packaged tests exercised project creation, note autosave and reopen, and Plan Mode in both editions.

The actual device upgraded in place from 3.1.0.12 to Full Copilot 3.1.0.13. Existing workspace and preference hashes matched before and after upgrade. The installed Notes app opened and closed an isolated workspace successfully. In the 5-second sample with both windows running, Search and Desktop totaled 214.42 MiB of private working set and 267.99 MiB of private commit. They recorded 359.37 ms of combined CPU time, 120 process read bytes and zero process write bytes during the sample. The pre-existing Ollama service remained separate. The GPU reported zero model VRAM after the test.

Low-memory and integrated-only hardware, a live microphone recording, laptop battery life, a sustained multi-hour memory soak and a clean machine without the Microsoft VC framework require follow-up. The inference samples do not establish peak RAM across every worker. Short WPF process samples do not establish an application-wide CPU or power reduction. The PowerShell path auto-adds the framework when missing. Direct MSIX installation depends on Windows already having the framework.

## v3.1.0.17 Windows setup verification

A fresh Windows 11 Enterprise Evaluation x64 guest on build 26300.9457 used virtual graphics and inbox Windows tools. With no Mercury certificate enrolled, direct deployment of the original Lite Universal MSIX failed with `0x800B0109`. All four existing MSIX files passed publisher, signature, variant and SHA-256 verification on the signing machine. The setup-only release keeps those package bytes and Windows package revisions 13–16. A one-byte change to a test copy failed both SHA-256 comparison and Windows signature validation.

| Clean guest operation | Result |
| --- | --- |
| First install from the extracted, checksum-matched ZIP | Passed. The default Lite Universal package installed after UAC and explicit certificate consent. Windows verified the original package signature after enrollment. |
| Cancellation at UAC or at the certificate dialog | Passed for each. Mercury stayed unregistered and the certificate was absent. |
| Certificate scope and policy | The physical certificate entry appeared in Local Computer Trusted People. The physical Current User store and Trusted Root remained free of the certificate. PowerShell scopes stayed undefined and Smart App Control remained in Evaluation mode. |
| Application activation | Notes opened and saved a synthetic note. Ctrl+Alt+Space opened Search. |
| Edition switch and direct MSIX upgrade | Setup switched from Lite Universal 3.1.0.16 to Lite Copilot 3.1.0.15 with Notes and resident Search running. Windows App Installer then upgraded to Lite Universal 3.1.0.16. The original test note reopened with the same title and text. |
| PowerShell 5.1 and 7 | Both downloaded the exact candidate binary from the test fixture, verified its checksum, and started it on the signing machine. |
| Framework verification | The exact launcher accepted the Microsoft-signed dependency. Windows deployed Lite Universal alongside the downloaded dependency and upgraded the framework from 14.0.30704.0 to 14.0.33321.0. Inbox App Installer protected the existing framework registration, so automatic acquisition with the framework entirely absent remains unverified. |

The guest exercised default Smart App Control Evaluation. Smart App Control enforcement and custom enterprise application policies remain unverified. The self-signed distribution can face Windows reputation or policy blocks. The MSIX signatures have no timestamp and the publisher certificate expires November 24, 2028.
