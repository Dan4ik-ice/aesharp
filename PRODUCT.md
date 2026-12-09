# Product

<!-- impeccable:product-schema 1 -->

## Platform

windows

## Stack

- **Application & Business Logic:** C# 14, .NET 10 LTS
- **Native Performance Modules:** C++20 (exposed via controlled C ABI interfaces)
- **Desktop UI:** Avalonia UI (MVVM architecture)
- **GPU & Rendering:** Direct3D 12 via Vortice.Windows, HLSL + DirectX Shader Compiler (DXC), SkiaSharp (selected 2D graphics)
- **Media & Audio:** FFmpeg (decoding, encoding, media processing), WASAPI (audio integration)
- **Storage & Serialization:** SQLite (metadata and indexing), System.Text.Json (project serialization)
- **Testing:** xUnit

## Users

Professional motion designers, video editors, VFX artists, animators, and creative professionals—ranging from experienced Adobe After Effects users to independent creators who need a powerful, professional desktop creative tool.

## Product Purpose

Motion Studio is a professional desktop motion graphics and visual effects application inspired by Adobe After Effects. It enables users to create complex multi-layer compositions, precise keyframe animations, advanced timeline edits, masks, visual effects, typography, vector shapes, and professional video/image composites.

Success means delivering a serious, high-performance professional creative tool—not a simplified video editor—built incrementally from a solid foundation and working professional UI.

## Positioning

A modern, high-performance alternative to legacy motion graphics tools, built on its own rendering engine, animation system, compositing pipeline, and extensible plugin architecture. Its differentiators are performance, architectural flexibility, a modern professional interface, deep GPU acceleration, and a modular native C# / C++ architecture.

## Operating Context

- **Target OS:** Windows 10 and Windows 11 (64-bit), initial and primary target.
- **Core Workflows:** Multi-layer timeline and layer management, keyframe animation and Graph Editor, real-time composition preview in a dedicated DirectX viewport, GPU-accelerated effects and compositing, text and vector shape animation, masking and blending modes, and professional video/image export.

## Capabilities and Constraints

- **Architecture:** Modular monolithic architecture with strict separation between UI, Core, Rendering, and Media Engine; hybrid CPU/GPU rendering; asynchronous processing and multithreaded rendering; efficient RAM and VRAM caching; professional undo/redo and autosave systems; extensible plugin SDK.
- **Language Boundaries:** C# is the primary application language; C++20 is used only where native performance or low-level hardware access is necessary.
- **UI & Rendering Separation:** Avalonia UI handles the desktop interface only—not the main composition rendering pipeline. The rendering engine must remain independent of the UI framework, with a dedicated DirectX composition viewport integrated into Avalonia.
- **Scope Discipline:** Do not introduce unnecessary technologies or dependencies; prioritize architecture, performance, stability, and long-term maintainability.

## Product Principles

1. **Professional Depth Over Simplification:** Every workflow—timeline, Graph Editor, compositing, and export—must meet the expectations of experienced motion designers and VFX artists.
2. **Strict Separation of Concerns:** Keep UI (Avalonia/MVVM), Core, Rendering (D3D12/C++), and Media Engine cleanly decoupled so each can evolve and be tested independently.
3. **Performance as a First-Class Feature:** Leverage Direct3D 12, multithreaded rendering, and disciplined RAM/VRAM caching for responsive real-time preview.
4. **Incremental, Solid Foundations:** Build a clean, maintainable, testable foundation and working professional UI before layering on advanced rendering and effects.
