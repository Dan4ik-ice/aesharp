# Technology Stack

## Core Runtime & Languages
| Technology | Responsibility |
|---|---|
| **C# 14 / .NET 10 LTS** | Primary application language, business logic, domain models, MVVM, and orchestration |
| **C++20** | Performance-critical native modules exposed via controlled C ABI interfaces |

## Desktop UI
| Technology | Responsibility |
|---|---|
| **Avalonia UI** | Cross-platform-capable desktop UI framework (targeting Windows 10/11 64-bit) |
| **MVVM** | UI separation pattern for ViewModels, commands, and data binding |
| **Microsoft.Extensions.DependencyInjection** | Composition root and service lifetime management |

## Rendering & Graphics (Planned)
| Technology | Responsibility |
|---|---|
| **Direct3D 12** | Primary GPU rendering backend for composition compositing and effects |
| **Vortice.Windows** | Managed .NET bindings for Direct3D 12 and Windows graphics APIs |
| **HLSL & DXC** | GPU shaders and DirectX Shader Compiler |
| **SkiaSharp** | Selected 2D graphics operations |

## Media & Audio (Planned)
| Technology | Responsibility |
|---|---|
| **FFmpeg** | Video decoding, encoding, and media processing |
| **WASAPI** | Low-latency Windows audio integration |

## Data, Serialization & Testing
| Technology | Responsibility |
|---|---|
| **System.Text.Json** | Project file serialization and deserialization |
| **SQLite** | Metadata and media indexing |
| **xUnit** | Automated unit and integration testing |
