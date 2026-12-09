# Roadmap

## Phase 1: Technical Foundation (Current)
**Goal:** Establish documentation, solution structure, centralized package management, DI, MVVM, and test infrastructure.
- **Milestones:**
  - Root documentation (`PRODUCT.md`, `ARCHITECTURE.md`, `ROADMAP.md`, `TECH_STACK.md`).
  - `MotionStudio.sln` with `Domain`, `Core`, `Application`, `UI`, and `Tests` projects.
  - Centralized NuGet management (`Directory.Packages.props`).
  - Avalonia UI shell with MVVM and `Microsoft.Extensions.DependencyInjection`.
- **Acceptance Criteria:**
  - `dotnet build` succeeds with zero errors across all projects.
  - `dotnet test` executes and passes baseline unit tests.
  - Core and Domain have zero dependencies on UI or rendering libraries.

## Phase 2: Workspace Shell & Project System
**Goal:** Build the core desktop workspace, project serialization, and undo/redo foundation.
- **Milestones:**
  - Docking/panel workspace layout (Project, Composition, Timeline, Inspector).
  - `System.Text.Json` project save/load and autosave service.
  - Command-based undo/redo stack.
- **Acceptance Criteria:**
  - Users can create, save, and reopen a project with compositions and layers.
  - Undo/redo reliably reverses and reapplies state mutations.

## Phase 3: Timeline, Layers & Keyframe Animation
**Goal:** Implement multi-layer timeline editing, keyframe interpolation, and Graph Editor.
- **Milestones:**
  - Layer management (transform, parenting, blending modes, in/out points).
  - Keyframe system with linear, Bezier, and hold interpolation.
  - Interactive Timeline and Graph Editor UI.
- **Acceptance Criteria:**
  - Keyframed properties evaluate deterministically at any frame/timecode.

## Phase 4: Direct3D 12 Rendering & Viewport Integration
**Goal:** Integrate the dedicated D3D12 composition viewport into Avalonia.
- **Milestones:**
  - `MotionStudio.Rendering.D3D12` with Vortice.Windows and DXC/HLSL pipeline.
  - Avalonia native viewport host for real-time composition preview.
  - RAM/VRAM caching and asynchronous frame scheduling.
- **Acceptance Criteria:**
  - Real-time multi-layer compositing and preview at target frame rates.

## Phase 5: Media Engine, Effects, Text & Shapes
**Goal:** Add FFmpeg/WASAPI media I/O, GPU effects, vector shapes, masks, and typography.
- **Milestones:**
  - FFmpeg video/image import and export pipeline.
  - WASAPI audio playback and waveform sync.
  - GPU-accelerated effects, masks, vector shapes, and text layers.

## Phase 6: Plugin SDK & Production Hardening
**Goal:** Expose extensible plugin APIs and harden performance, stability, and UX.
- **Milestones:**
  - Public Plugin SDK contracts and loader.
  - Profiling, memory/VRAM leak checks, and crash recovery.
