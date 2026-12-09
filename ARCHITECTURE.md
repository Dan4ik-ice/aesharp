# Architecture

## Overview

Motion Studio is designed as a **modular monolithic desktop application** with strict boundaries between UI, Application, Core/Domain, Rendering, and Media Engine layers.

```
┌──────────────────────────────────────────────────────────┐
│                  MotionStudio.UI                         │
│         Avalonia UI · MVVM · DI · Viewport Host          │
└───────────────────────────┬──────────────────────────────┘
                            │
┌───────────────────────────▼──────────────────────────────┐
│               MotionStudio.Application                   │
│     Use Cases · Commands · Undo/Redo · Project I/O       │
└──────────────┬───────────────────────────┬───────────────┘
               │                           │
┌──────────────▼──────────┐   ┌────────────▼───────────────┐
│   MotionStudio.Core     │   │  Rendering & Media (Future)│
│  Engine Abstractions    │   │  D3D12 · HLSL · FFmpeg     │
│  Caching · Scheduling   │   │  WASAPI · C++20 C ABI      │
└──────────────┬──────────┘   └────────────────────────────┘
               │
┌──────────────▼──────────┐
│  MotionStudio.Domain    │
│  Compositions · Layers  │
│  Keyframes · Timelines  │
└─────────────────────────┘
```

## Modules & Dependencies

1. **`MotionStudio.Domain`**
   - Pure domain models, value objects, and invariants: compositions, layers, timelines, keyframes, interpolation curves, masks, transforms, and project metadata.
   - **Dependencies:** None (pure .NET 10, zero UI or rendering dependencies).

2. **`MotionStudio.Core`**
   - Engine-agnostic abstractions and shared infrastructure: rendering contracts (`IRenderEngine`, `IViewportHost`), media decoding/encoding contracts, RAM/VRAM cache interfaces, task scheduling, and plugin SDK contracts.
   - **Dependencies:** `MotionStudio.Domain`.

3. **`MotionStudio.Application`**
   - Application services, use cases, command/undo-redo pipeline, autosave orchestration, and project serialization (`System.Text.Json`).
   - **Dependencies:** `MotionStudio.Core`, `MotionStudio.Domain`.

4. **`MotionStudio.UI`**
   - Avalonia UI desktop shell, MVVM ViewModels, Dependency Injection composition root, and the future native DirectX viewport host control.
   - **Dependencies:** `MotionStudio.Application`, `MotionStudio.Core`, `MotionStudio.Domain`.

5. **Future Native & Engine Modules (Planned)**
   - `MotionStudio.Rendering.D3D12`: Direct3D 12 backend via Vortice.Windows, HLSL/DXC shader pipeline, and hybrid CPU/GPU compositing.
   - `MotionStudio.Media`: FFmpeg decoding/encoding and WASAPI audio integration.
   - `MotionStudio.Native`: C++20 performance-critical modules exposed via controlled C ABI interfaces.

## Rendering Architecture (Planned)

- **UI Independence:** Avalonia UI renders only the application chrome, panels, timeline, and controls. It does **not** render composition frames.
- **Dedicated Viewport:** A native Direct3D 12 swap-chain / surface is hosted inside an Avalonia control for real-time composition preview.
- **Hybrid CPU/GPU Pipeline:** Frame graph evaluation, keyframe interpolation, and scheduling run asynchronously on background threads; pixel compositing, effects, and blending execute on D3D12.
- **Caching:** Disciplined RAM frame cache and VRAM texture/render-target pool with eviction policies.

## Design Principles

- **Strict Separation of Concerns:** Domain and Core never reference Avalonia, Vortice, or FFmpeg directly.
- **Incremental Delivery:** Establish a solid, testable foundation and working UI shell before implementing advanced rendering and effects.
- **Controlled Native Interop:** C++20 is used only where native performance or low-level hardware access is required, behind clean C ABI boundaries.
