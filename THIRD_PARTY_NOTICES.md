# Third-party notices

The portable package includes the following runtime components and their notices in the `licenses` folder.

| Component | License | Source |
| --- | --- | --- |
| Markdig 1.6.0 | BSD 2-Clause | [Markdig release license](https://github.com/xoofx/markdig/blob/1.6.0/license.txt) |
| NAudio.Wasapi and NAudio.Core 2.3.0 | MIT | [NAudio release license](https://github.com/naudio/NAudio/blob/v2.3.0/license.txt) |
| Microsoft .NET Runtime and Windows Desktop 10.0.15 | MIT, .NET Library License and Windows SDK License, with third-party notices | [.NET runtime](https://github.com/dotnet/runtime) and [WPF](https://github.com/dotnet/wpf) |
| Windows SDK for .NET 10.0.19041.57 | Microsoft Windows SDK terms | [Package](https://www.nuget.org/packages/Microsoft.Windows.SDK.NET.Ref/10.0.19041.57) · [License](https://aka.ms/WinSDKLicenseURL) |
| ONNX Runtime 1.31.1 | MIT with separate third-party notices | [ONNX Runtime](https://github.com/microsoft/onnxruntime) |
| Sherpa-ONNX 1.13.8 | Apache 2.0 | [Sherpa-ONNX](https://github.com/k2-fsa/sherpa-onnx) |
| ONNX Runtime 1.28.2 for the Parakeet worker | MIT with separate third-party notices | [ONNX Runtime](https://github.com/microsoft/onnxruntime) |
| Tokenizers.DotNet 1.4.1 and Hugging Face Tokenizers | MIT and Apache 2.0 | [Tokenizers.DotNet](https://github.com/sappho192/Tokenizers.DotNet), [Hugging Face Tokenizers](https://github.com/huggingface/tokenizers) |


Granite Embedding Small English R2 is Apache 2.0. Mercury uses the ONNX Community INT8 conversion with IBM's tokenizer. Model weights and test recordings are excluded from the portable package. [IBM model card](https://huggingface.co/ibm-granite/granite-embedding-small-english-r2) · [ONNX conversion](https://huggingface.co/onnx-community/granite-embedding-small-english-r2-ONNX)


Mercury's icon and interface glyphs are original. The app uses Windows-installed Georgia, Segoe UI, and Cascadia Mono or Consolas. Font files are supplied by Windows.

Design references include Obsidian's tabs and backlinks, iA Writer's reading area, and Apple Music for Mac's sidebar and compact controls. Mercury uses original interface glyphs and native Windows controls. [Obsidian tabs](https://help.obsidian.md/tabs) · [Obsidian backlinks](https://help.obsidian.md/plugins/backlinks) · [iA Writer](https://ia.net/writer) · [Apple Music for Mac](https://support.apple.com/guide/music/welcome/mac) · [Apple motion guidance](https://developer.apple.com/design/human-interface-guidelines/motion)
## Mercury Glass shader

Mercury Search adapts capsule refraction and bevel math from [alphamerics/liquid-glass](https://github.com/alphamerics/liquid-glass/blob/fe28a1ce90c90bafd9e6fba5088ea08c0126765a/src/surface/liquid_composition.hlsl). The [MIT license](licenses/alphamerics-liquid-glass-MIT.txt) applies to those portions.


The separately installed [Ollama runtime](https://github.com/ollama/ollama/blob/main/LICENSE) uses MIT. [Qwen3.5-4B](https://huggingface.co/Qwen/Qwen3.5-4B) and [Qwen3-Embedding-0.6B](https://huggingface.co/Qwen/Qwen3-Embedding-0.6B) use Apache 2.0. [Docling.rs code](https://github.com/docling-project/docling.rs) and [its model notices](https://github.com/docling-project/docling.rs/blob/master/docs/MODELS_NOTICE.md) apply to optional local document extraction. Mercury artwork is original to this project. UI typography uses Windows Segoe fonts.

## Windows runtime and offline transcription

Parts of the Windows .NET distribution are governed by the [.NET Library License](https://dotnet.microsoft.com/en-us/dotnet_library_license.htm) and the [Windows SDK License](https://learn.microsoft.com/en-us/legal/windows-sdk/license). See Microsoft's [Windows .NET license inventory](https://github.com/dotnet/core/blob/main/license-information-windows.md) and [Windows SDK redistributable list](https://learn.microsoft.com/en-us/legal/windows-sdk/redist).

Mercury downloads the optional Parakeet Unified English 0.6B INT8 conversion separately from Sherpa-ONNX. The original model uses the NVIDIA Open Model License. [NVIDIA model card and terms](https://huggingface.co/nvidia/parakeet-unified-en-0.6b)

## Source license and redistribution

The root MIT license applies to Mercury's original source code. Third-party code and dependencies retain their own terms. Keep the upstream shader notice with the adapted code. Model weights, Windows-provided fonts and project artwork are outside Mercury's MIT grant. Check the applicable Microsoft terms before redistributing the Windows binaries, and check upstream terms before bundling model weights or conversions. The Parakeet INT8 conversion is downloaded separately. Verify the terms for the exact conversion before redistributing it. The legacy Foldwell notepad artwork is excluded from the source license, and this repository does not document a separate redistribution grant for it. Docling.rs and its extraction models are separate installations.
