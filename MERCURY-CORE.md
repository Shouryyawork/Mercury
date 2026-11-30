# Mercury Core in Full

Mercury Core coordinates local inference for Mercury Search and Mercury Desktop. Both apps connect to it through one on-demand, current-user, session-scoped Windows named pipe. The broker serializes inference on one local-only Ollama endpoint. Search for apps, files, or clipboard items before starting any AI setup.

Qwen3.5-4B Q4_K_M handles generation and image analysis. The Ask Mercury composer sends `think: false` for Qwen Fast and `think: true` for Qwen Thinking. Both stream from the same model. Default model residency is 30 seconds. Mercury Core settings preserve previously saved preferences. **Stop all AI activity** cancels Mercury requests across both apps. **Release AI memory** unloads Qwen on request. Mercury checks for GPU offload before sending a Qwen prompt. [Ollama thinking controls](https://docs.ollama.com/capabilities/thinking)

When Mercury starts Ollama, it allows one loaded model and one inference request at a time. The broker exits after at least 45 seconds of inactivity, extended as needed to honor the configured model residency. This shuts down the managed Ollama process and its children. Ollama servers started outside the current Mercury broker follow their own process lifecycle.

## Set up local inference

Install the Windows build of Ollama. **Reconnect Ollama** in Mercury Core can start a supported local install when no service is listening. If you run Ollama yourself, close your tray service before launching a local-only server from PowerShell. [Ollama for Windows](https://docs.ollama.com/windows)

```powershell
$env:OLLAMA_HOST = '127.0.0.1:11434'
$env:OLLAMA_NO_CLOUD = '1'
$env:OLLAMA_NUM_PARALLEL = '1'
$env:OLLAMA_MAX_LOADED_MODELS = '1'
ollama serve
```

In a second terminal, download the primary model and, optionally, the CPU-based semantic retrieval model. The two occupy approximately 3.32 GB and 0.64 GB on disk.

```powershell
ollama pull qwen3.5:4b
ollama pull qwen3-embedding:0.6b
```

Both apps support the existing `TITANIUM_OLLAMA_PORT` override for another loopback port. Mercury checks that the server is in local-only mode before sending data. Ask Mercury works offline once the model is installed. The local MSIX omits the separate Ollama runtime and model weights.

Mercury Memory indexes notes, projects and transcripts for retrieval. Settings → Workspace → Update Database analyzes changed notes, projects and historical transcripts. Lexical retrieval can use recent notes while they are still pending indexing. Derived knowledge and conversation history stay in the existing workspace directory.

## Offline transcription

The separate Parakeet worker runs only when you choose **Transcribe offline**. Mercury Core can install, repair or remove the Parakeet model. Recording, playback and reading a saved transcript do not start a model. Parakeet saves decoded text with passage time ranges. Editing and creating a note from the transcript are separate actions.

## Documents and screen context

Markdown and text attachments work directly. For structured PDF, DOCX and EML import, install [Docling.rs](https://github.com/docling-project/docling.rs) and set `TITANIUM_DOCLING` to the executable path, or place it at `%LOCALAPPDATA%\Foldwell\Models\Docling\docling-rs.exe`. Rich-layout and scanned PDF extraction require the corresponding local model files. Ask Mercury can also render and analyze a selected PDF page with Windows.

Screen context is user-invoked and used for one reply. UI Automation runs a selected action only after user confirmation and revalidation. Model output does not invoke arbitrary commands.

[Qwen3.5-4B model documentation](https://huggingface.co/Qwen/Qwen3.5-4B) · [Ollama Qwen3.5 4B model](https://ollama.com/library/qwen3.5%3A4b) · [Ollama local-only configuration](https://docs.ollama.com/faq#how-do-i-disable-ollama-s-cloud-features)
