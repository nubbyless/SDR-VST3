/*  Display.SpectrumLayer.cs

This file is part of a program that implements a Software-Defined Radio.

This code/file can be found on GitHub : https://github.com/ramdor/Thetis

Copyright (C) 2026 Richard Samphire MW0LGE

This program is free software; you can redistribute it and/or
modify it under the terms of the GNU General Public License
as published by the Free Software Foundation; either version 2
of the License, or (at your option) any later version.

This program is distributed in the hope that it will be useful,
but WITHOUT ANY WARRANTY; without even the implied warranty of
MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
GNU General Public License for more details.

You should have received a copy of the GNU General Public License
along with this program; if not, write to the Free Software
Foundation, Inc., 51 Franklin Street, Fifth Floor, Boston, MA  02110-1301, USA.

The author can be reached by email at

mw0lge@grange-lane.co.uk
*/
//
//============================================================================================//
// Dual-Licensing Statement (Applies Only to Author's Contributions, Richard Samphire MW0LGE) //
// ------------------------------------------------------------------------------------------ //
// For any code originally written by Richard Samphire MW0LGE, or for any modifications       //
// made by him, the copyright holder for those portions (Richard Samphire) reserves the       //
// right to use, license, and distribute such code under different terms, including           //
// closed-source and proprietary licences, in addition to the GNU General Public License      //
// granted above. Nothing in this statement restricts any rights granted to recipients under  //
// the GNU GPL. Code contributed by others (not Richard Samphire) remains licensed under      //
// its original terms and is not affected by this dual-licensing statement in any way.        //
// Richard Samphire can be reached by email at :  mw0lge@grange-lane.co.uk                    //
//============================================================================================//

// Adapted from Richard Samphire (MW0LGE)'s ramdor/Thetis `dev` files DisplayD3DSpectrum.cs and
// Shaders/Spectrum.hlsl (spectrumVS / spectrumPS) to this fork's Vortice partial-class Display
// and private deferred-context D3D11 submission (ExecuteCommandList with restoreContextState: true,
// matching Ramdor's ShaderRenderer isolation from D2D inside BeginDraw/EndDraw).
//
// Phase 2: unified 2D GPU spectrum layer - crest-to-baseline fill, spectral peak-hold and live
// trace are rendered together into ONE offscreen W x H texture per RX slot with ONE instanced
// DrawInstanced call (4 vertices x count*3 instances, layer = instance % 3 preserving Classic's
// per-column fill/peak/trace interleaving) and composited with ONE D2D DrawBitmap immediately
// after the column loop and before the glow composite. Replaces Display.Pan2DMesh.cs.
//
// Strict scope guard: plain 2D panadapters only (!draw3DHistory, !liveCustomFill, !live3DMapping,
// !liveUseColormap, !liveUseWaterfallSync, !_b3DMeshDrewFrame, GpuMesh3DOwnerRX != rx), GpuMeshEnabled
// on Hardware render path and !ForceCPURendering. Glow segments, noise floor, peak blobs, IMD
// labels, peak-hold decay and lineBrush colour selection remain on the untouched Classic code.

// Third-party: DirectX/GPU interop via Vortice.Windows (MIT License, Copyright (c) Amer Koleci and
// Contributors) and its SharpGenTools runtime layer (MIT). Full license texts ship with the app in the
// Licenses folder and live in the repo under Project Files\lib\licenses\.
using System;
using System.Numerics;
using Vortice.Direct2D1;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;

namespace Thetis
{
    partial class Display
    {
        #region GPU 2D spectrum layer fields

        private const int SpecLayerSlotCount = 2;   // index 0 = rx1, index 1 = rx2

        private static bool _specLayerShadersBuilt;
        private static bool _specLayerFailed;             // per-device failure latch (reset on device re-init / user toggle)
        private static ID3D11VertexShader _specLayerVS;
        private static ID3D11PixelShader _specLayerPS;
        private static ID3D11Buffer _specLayerCB;         // 48 bytes: pane, style, peak_colour
        private static ID3D11BlendState _specLayerBlend;  // premultiplied SrcOver (One / InverseSourceAlpha)
        private static ID3D11RasterizerState _specLayerRS; // CullNone, Solid, ScissorEnable
        private static ID3D11DeviceContext _specLayerDeferred; // private command recording, isolated from D2D's immediate state

        private static int _specLayerLutVersion;          // bumped by brush rebuild hooks
        private static bool _specLayerLoggedActive;
        private static readonly bool[] _specLayerSlotLogged = new bool[SpecLayerSlotCount];
        private static bool _specLayer3DGuardLogged;

        private struct SpecLayerLutKey
        {
            internal bool Valid;
            internal int Shift, Height, Version;
            internal ID2D1Brush FillBrush, LineBrush;
            internal Vector4 FillSolid, LineSolid;
            internal float FillStartY, FillEndY, LineStartY, LineEndY;
        }

        private sealed class SpecLayerState
        {
            internal ID3D11Texture2D LayerTex;             // W x H, BGRA8, RT + shader resource
            internal ID3D11RenderTargetView LayerRTV;
            internal ID2D1Bitmap LayerBitmap;              // D2D shared bitmap wrapping LayerTex
            internal ID3D11Texture2D LevelsTex;            // Cols x 1, R32G32_Float (liveY_local, peakY_local)
            internal ID3D11ShaderResourceView LevelsSRV;
            internal ID3D11Texture2D LutTex;               // H x 2, R32G32B32A32_Float (row 0 fill, row 1 trace)
            internal ID3D11ShaderResourceView LutSRV;
            internal int W, H, Cols;

            internal float[] Levels;                       // grow-only CPU scratch, 2 * Cols
            internal Vector4[] LutPixels;                  // grow-only CPU scratch, 2 * H non-premultiplied RGBA
            internal GradientStop[] StopBuf;               // reused gradient stop buffer
            internal SpecLayerLutKey LutKey;
        }

        private static readonly SpecLayerState[] _specLayer =
        {
            new SpecLayerState(),
            new SpecLayerState(),
        };

        private struct SpecLayerConstants
        {
            public Vector4 Pane;        // width, height, points, decimation
            public Vector4 Style;       // line width, AA, fill (0/1), peak mode (0 off, 1 line, 2 fill)
            public Vector4 PeakColour;  // non-premultiplied RGBA
        }

        #endregion

        #region GPU 2D spectrum layer HLSL (adapted from Ramdor Shaders/Spectrum.hlsl)

        // Copyright (C) 2026 Richard Samphire MW0LGE - GPL v2 or later (see file header).
        // Early-outs return with w = 1 and extent = 0 so degenerate strips have zero area
        // instead of a zero-w clip position.
        private const string SPEC_LAYER_HLSL = @"
            cbuffer Spectrum : register(b0)
            {
                float4 pane;       // width, height, points, decimation
                float4 style;      // line width, AA, fill, peak mode (0 off, 1 line, 2 fill)
                float4 peak_colour;
            };

            Texture2D<float2> levels : register(t0);
            Texture2D<float4> colours : register(t1);

            struct Vertex
            {
                float4 position : SV_Position;
                float2 local : TEXCOORD0;
                nointerpolation float2 extent : TEXCOORD1;
                nointerpolation uint layer : TEXCOORD2;
            };

            Vertex spectrumVS(uint corner : SV_VertexID, uint instance : SV_InstanceID)
            {
                Vertex v = (Vertex)0;
                v.position = float4(0, 0, 0, 1);
                uint count = (uint)pane.z;
                // Preserve Classic's column order for wide lines, translucent fills and peaks.
                uint layer = instance % 3;
                uint i = instance / 3;
                bool fill = layer == 0 || (layer == 1 && style.w == 2);
                if ((layer == 0 && style.z == 0) || (layer == 1 && style.w == 0) ||
                    (!fill && i == 0))
                {
                    v.extent = float2(0, 0);
                    return v;
                }

                float2 y = levels.Load(int3(i, 0, 0));
                float x = i * pane.w + 0.5;
                float2 a, b;
                if (fill)
                {
                    a = float2(x, y.x + 0.5);
                    b = float2(x, layer == 0 ? pane.y + 0.5 : y.y + 0.5);
                }
                else
                {
                    float2 prev = levels.Load(int3(i - 1, 0, 0));
                    a = float2(x - pane.w, (layer == 1 ? prev.y : prev.x) + 0.5);
                    b = float2(x, (layer == 1 ? y.y : y.x) + 0.5);
                    // Give each aliased vertex to the outgoing segment. Pixel-centre endpoints
                    // otherwise fall on two triangle edges and can be rejected by both at a turning point.
                    if (style.y == 0)
                    {
                        float2 bias = normalize(b - a) * (1.0 / 64.0);
                        a -= bias;
                        b += i + 1 == count ? bias : -bias;
                    }
                    // Align internal joins of flat runs to pixel boundaries, like Classic's merged segments.
                    if (layer == 2 && a.y == b.y && style.y > 0)
                    {
                        if (i > 1 && levels.Load(int3(i - 2, 0, 0)).x == y.x) a.x += 0.5;
                        if (i + 1 < count && levels.Load(int3(i + 1, 0, 0)).x == y.x) b.x += 0.5;
                    }
                }

                float len = length(b - a);
                float half_width = (fill ? pane.w : style.x) * 0.5;
                if (len == 0 || half_width <= 0)
                {
                    v.extent = float2(0, 0);
                    return v;
                }
                float2 axis = (b - a) / len;
                float2 normal = float2(-axis.y, axis.x);
                float2 extent = float2(len * 0.5, half_width);
                float2 sign_xy = float2(corner & 1, corner >> 1) * 2 - 1;
                float2 local = sign_xy * (extent + style.y * 0.5);
                float2 p = (a + b) * 0.5 + axis * local.x + normal * local.y;
                v.position = float4(p / pane.xy * float2(2, -2) + float2(-1, 1), 0, 1);
                v.local = local;
                v.extent = extent;
                v.layer = layer;
                return v;
            }

            float4 spectrumPS(Vertex v) : SV_Target
            {
                float4 colour = v.layer == 1 ? peak_colour :
                    colours.Load(int3((int)v.position.y, v.layer == 2 ? 1 : 0, 0));
                // Subpixel strips cannot cover more of a pixel than their width.
                float2 coverage = min(2 * v.extent, saturate(v.extent - abs(v.local) + 0.5));
                float alpha = colour.a * (style.y > 0 ? coverage.x * coverage.y : 1);
                return float4(colour.rgb * alpha, alpha);
            }
            ";

        #endregion

        #region GPU 2D spectrum layer lifecycle

        private static Vector4 SpecLayerVec(Color4 c) => new Vector4(c.R, c.G, c.B, c.A);

        private static Vector4 SpecLayerSolidOf(ID2D1Brush b) =>
            b is ID2D1SolidColorBrush s ? SpecLayerVec(s.Color) : Vector4.Zero;

        /// <summary>Call whenever the LG fill or data-line brushes are rebuilt so the
        /// cached colour LUT is refreshed on the next frame.</summary>
        private static void SpectrumLayerBrushesChanged()
        {
            _specLayerLutVersion++;
        }

        /// <summary>Called from setup when the GPU mesh checkbox is toggled off so a later
        /// re-enable gets a clean retry after an earlier device-specific failure.</summary>
        internal static void ResetSpectrumLayerFailureLatch()
        {
            _specLayerFailed = false;
        }

        private static void ReleaseSpecLayerSlotGpu(SpecLayerState s)
        {
            s.LayerBitmap?.Dispose(); s.LayerBitmap = null;
            s.LayerRTV?.Dispose(); s.LayerRTV = null;
            s.LayerTex?.Dispose(); s.LayerTex = null;
            s.LevelsSRV?.Dispose(); s.LevelsSRV = null;
            s.LevelsTex?.Dispose(); s.LevelsTex = null;
            s.LutSRV?.Dispose(); s.LutSRV = null;
            s.LutTex?.Dispose(); s.LutTex = null;
            s.W = 0; s.H = 0; s.Cols = 0;
            s.LutKey.Valid = false;
        }

        /// <summary>Releases only the D2D bitmap wrappers; GPU textures survive ResizeBuffers.</summary>
        private static void ReleaseSpectrumLayerFrameState()
        {
            for (int i = 0; i < SpecLayerSlotCount; i++)
            {
                _specLayer[i].LayerBitmap?.Dispose();
                _specLayer[i].LayerBitmap = null;
            }
        }

        /// <summary>Releases all device-owned resources WITHOUT touching the failure latch
        /// (used by the failure path, which must keep the latch set so it never recompiles).</summary>
        private static void ReleaseSpectrumLayerDeviceObjects()
        {
            ReleaseSpectrumLayerFrameState();
            for (int i = 0; i < SpecLayerSlotCount; i++)
                ReleaseSpecLayerSlotGpu(_specLayer[i]);

            _specLayerDeferred?.Dispose(); _specLayerDeferred = null;
            _specLayerVS?.Dispose(); _specLayerVS = null;
            _specLayerPS?.Dispose(); _specLayerPS = null;
            _specLayerCB?.Dispose(); _specLayerCB = null;
            _specLayerBlend?.Dispose(); _specLayerBlend = null;
            _specLayerRS?.Dispose(); _specLayerRS = null;
            _specLayerShadersBuilt = false;
        }

        /// <summary>Full teardown on device shutdown / re-init (resets the failure latch
        /// so the fresh device gets its own attempt).</summary>
        private static void ReleaseSpectrumLayerObjects()
        {
            ReleaseSpectrumLayerDeviceObjects();
            _specLayerFailed = false;
            _specLayerLoggedActive = false;
            _specLayer3DGuardLogged = false;
            for (int i = 0; i < SpecLayerSlotCount; i++)
                _specLayerSlotLogged[i] = false;
        }

        private static bool BuildSpectrumLayerPipeline(ID3D11Device device)
        {
            if (_specLayerShadersBuilt && _specLayerDeferred != null) return true;
            if (_specLayerShadersBuilt || _specLayerDeferred != null) ReleaseSpectrumLayerDeviceObjects();
            try
            {
                byte[] vsBytes = Vortice.D3DCompiler.Compiler.Compile(SPEC_LAYER_HLSL, "spectrumVS", "SpectrumLayer.hlsl", "vs_4_0",
                    Vortice.D3DCompiler.ShaderFlags.None, Vortice.D3DCompiler.EffectFlags.None).ToArray();
                byte[] psBytes = Vortice.D3DCompiler.Compiler.Compile(SPEC_LAYER_HLSL, "spectrumPS", "SpectrumLayer.hlsl", "ps_4_0",
                    Vortice.D3DCompiler.ShaderFlags.None, Vortice.D3DCompiler.EffectFlags.None).ToArray();

                // Ramdor ShaderRenderer pattern: record our D3D11 work on a private deferred
                // context and submit via ImmediateContext.ExecuteCommandList(batch, true) so
                // Direct2D's immediate-context state cache and BeginDraw state stay untouched.
                _specLayerDeferred = device.CreateDeferredContext();
                _specLayerVS = device.CreateVertexShader(vsBytes, null);
                _specLayerPS = device.CreatePixelShader(psBytes);

                _specLayerCB = device.CreateBuffer(new BufferDescription(48, BindFlags.ConstantBuffer, ResourceUsage.Default, CpuAccessFlags.None));
                _specLayerBlend = device.CreateBlendState(new Vortice.Direct3D11.BlendDescription(
                    Vortice.Direct3D11.Blend.One, Vortice.Direct3D11.Blend.InverseSourceAlpha,
                    Vortice.Direct3D11.Blend.One, Vortice.Direct3D11.Blend.InverseSourceAlpha));
                _specLayerRS = device.CreateRasterizerState(new RasterizerDescription(CullMode.None, Vortice.Direct3D11.FillMode.Solid)
                {
                    ScissorEnable = true,
                });

                _specLayerShadersBuilt = true;
                return true;
            }
            catch (Exception e)
            {
                Common.LogString("GPU 2D spectrum layer: pipeline build failed - latching off: " + e);
                ReleaseSpectrumLayerDeviceObjects();
                return false;
            }
        }

        private static bool EnsureSpecLayerSheet(ID3D11Device device, int slot, int w, int h, int cols)
        {
            SpecLayerState s = _specLayer[slot];
            if (s.LayerTex != null && s.LevelsTex != null && s.LutTex != null &&
                s.W == w && s.H == h && s.Cols == cols)
            {
                // textures survive ResizeBuffers, but the D2D shared bitmap dies with the
                // old render target (ReleaseSpectrumLayerFrameState) - rebuild the wrapper
                if (s.LayerBitmap != null) return true;
                try
                {
                    using IDXGISurface surf = s.LayerTex.QueryInterface<IDXGISurface>();
                    s.LayerBitmap = _d2dRenderTarget.CreateSharedBitmap(surf, new BitmapProperties(
                        new Vortice.DCommon.PixelFormat(Format.B8G8R8A8_UNorm, Vortice.DCommon.AlphaMode.Premultiplied)));
                    return true;
                }
                catch (Exception e)
                {
                    Common.LogString("GPU 2D spectrum layer: shared bitmap rebuild failed - latching off: " + e);
                    s.LayerBitmap?.Dispose(); s.LayerBitmap = null;
                    return false;
                }
            }

            try
            {
                ReleaseSpecLayerSlotGpu(s);

                s.LayerTex = device.CreateTexture2D(new Texture2DDescription()
                {
                    Width = (uint)w,
                    Height = (uint)h,
                    MipLevels = 1,
                    ArraySize = 1,
                    Format = Format.B8G8R8A8_UNorm,
                    SampleDescription = new SampleDescription(1, 0),
                    Usage = ResourceUsage.Default,
                    // ShaderResource is REQUIRED - without it D2D wraps the surface as
                    // CANNOT_DRAW and DrawBitmap fails at EndDraw (D2DERR_BITMAP_CANNOT_DRAW).
                    BindFlags = BindFlags.RenderTarget | BindFlags.ShaderResource,
                });
                s.LayerRTV = device.CreateRenderTargetView(s.LayerTex);

                using (IDXGISurface surf = s.LayerTex.QueryInterface<IDXGISurface>())
                {
                    s.LayerBitmap = _d2dRenderTarget.CreateSharedBitmap(surf, new BitmapProperties(
                        new Vortice.DCommon.PixelFormat(Format.B8G8R8A8_UNorm, Vortice.DCommon.AlphaMode.Premultiplied)));
                }

                s.LevelsTex = device.CreateTexture2D(new Texture2DDescription()
                {
                    Width = (uint)cols,
                    Height = 1,
                    MipLevels = 1,
                    ArraySize = 1,
                    Format = Format.R32G32_Float,
                    SampleDescription = new SampleDescription(1, 0),
                    Usage = ResourceUsage.Default,
                    BindFlags = BindFlags.ShaderResource,
                });
                s.LevelsSRV = device.CreateShaderResourceView(s.LevelsTex);

                // Width = H (one texel per vertical pixel row), Height = 2 (row 0 = fill, row 1 = trace)
                s.LutTex = device.CreateTexture2D(new Texture2DDescription()
                {
                    Width = (uint)h,
                    Height = 2,
                    MipLevels = 1,
                    ArraySize = 1,
                    Format = Format.R32G32B32A32_Float,
                    SampleDescription = new SampleDescription(1, 0),
                    Usage = ResourceUsage.Default,
                    BindFlags = BindFlags.ShaderResource,
                });
                s.LutSRV = device.CreateShaderResourceView(s.LutTex);

                s.W = w; s.H = h; s.Cols = cols;
                s.LutKey.Valid = false;
                return true;
            }
            catch (Exception e)
            {
                Common.LogString("GPU 2D spectrum layer: sheet build failed (" + w + "x" + h + ") - latching off: " + e);
                ReleaseSpecLayerSlotGpu(s);
                return false;
            }
        }

        #endregion

        #region GPU 2D spectrum layer colour LUT

        private static SpecLayerLutKey BuildSpecLayerLutKey(int shift, int H, ID2D1Brush fillBrush, ID2D1Brush lineBrush)
        {
            SpecLayerLutKey k = new SpecLayerLutKey
            {
                Valid = true,
                Shift = shift,
                Height = H,
                Version = _specLayerLutVersion,
                FillBrush = fillBrush,
                LineBrush = lineBrush,
                FillSolid = SpecLayerSolidOf(fillBrush),
                LineSolid = SpecLayerSolidOf(lineBrush),
            };
            if (fillBrush is ID2D1LinearGradientBrush fg)
            {
                k.FillStartY = fg.StartPoint.Y;
                k.FillEndY = fg.EndPoint.Y;
            }
            if (lineBrush is ID2D1LinearGradientBrush lg)
            {
                k.LineStartY = lg.StartPoint.Y;
                k.LineEndY = lg.EndPoint.Y;
            }
            return k;
        }

        private static bool SpecLayerLutKeyEquals(in SpecLayerLutKey a, in SpecLayerLutKey b)
        {
            return a.Valid == b.Valid &&
                a.Shift == b.Shift && a.Height == b.Height && a.Version == b.Version &&
                ReferenceEquals(a.FillBrush, b.FillBrush) && ReferenceEquals(a.LineBrush, b.LineBrush) &&
                a.FillSolid == b.FillSolid && a.LineSolid == b.LineSolid &&
                a.FillStartY == b.FillStartY && a.FillEndY == b.FillEndY &&
                a.LineStartY == b.LineStartY && a.LineEndY == b.LineEndY;
        }

        private static bool SampleSpecLayerBrush(SpecLayerState s, ID2D1Brush brush, int offset, int h, int shift, Vector4[] lut)
        {
            if (brush is ID2D1SolidColorBrush solid)
            {
                Vector4 rgba = SpecLayerVec(solid.Color);
                for (int i = 0; i < h; i++) lut[offset + i] = rgba;
                return true;
            }
            if (brush is ID2D1LinearGradientBrush gradient)
            {
                float start = gradient.StartPoint.Y;
                float span = gradient.EndPoint.Y - start;
                using (ID2D1GradientStopCollection stops = gradient.GradientStopCollection)
                {
                    int count = (int)stops.GradientStopCount;
                    if (count <= 0)
                    {
                        for (int i = 0; i < h; i++) lut[offset + i] = Vector4.Zero;
                        return true;
                    }
                    if (s.StopBuf == null || s.StopBuf.Length < count)
                        s.StopBuf = new GradientStop[Math.Max(count, 64)];
                    stops.GetGradientStops(s.StopBuf, (uint)count);

                    GradientStop[] points = s.StopBuf;
                    for (int y = 0; y < h; y++)
                    {
                        float p = span == 0f ? 0f : (y + shift - start) / span;
                        int i = 0;
                        while (i < count - 1 && p > points[i].Position) i++;
                        GradientStop a = points[Math.Max(i - 1, 0)];
                        GradientStop b = points[i];
                        float t = b.Position <= a.Position ? 1f : Math.Max(0f, Math.Min(1f, (p - a.Position) / (b.Position - a.Position)));
                        lut[offset + y] = Vector4.Lerp(SpecLayerVec(a.Color), SpecLayerVec(b.Color), t);
                    }
                    return true;
                }
            }
            return false;
        }

        private static bool EnsureAndUploadSpectrumLayerLut(ID3D11DeviceContext dc, SpecLayerState s, int shift, int H,
            ID2D1Brush fillBrush, ID2D1Brush lineBrush)
        {
            SpecLayerLutKey key = BuildSpecLayerLutKey(shift, H, fillBrush, lineBrush);
            if (s.LutKey.Valid && SpecLayerLutKeyEquals(s.LutKey, key)) return true;

            if (s.LutPixels == null || s.LutPixels.Length < 2 * H)
                s.LutPixels = new Vector4[2 * H];

            if (!SampleSpecLayerBrush(s, fillBrush, 0, H, shift, s.LutPixels)) return false;
            if (!SampleSpecLayerBrush(s, lineBrush, H, H, shift, s.LutPixels)) return false;

            unsafe
            {
                fixed (Vector4* src = s.LutPixels)
                {
                    // LutTex is H x 2; rowPitch H*16 puts row 0 at offset 0 and row 1 at H*16.
                    dc.UpdateSubresource((ID3D11Resource)s.LutTex, 0u, null, (IntPtr)src, (uint)(H * 16), 0u);
                }
            }

            s.LutKey = key;
            return true;
        }

        #endregion

        #region GPU 2D spectrum layer planning, render and fallback

        private static bool SpectrumLayerBrushesSupported(ID2D1Brush b)
        {
            return b is ID2D1SolidColorBrush || b is ID2D1LinearGradientBrush;
        }

        /// <summary>Cheap pure-managed guards evaluated before the column loop. Never touches
        /// _device or ImmediateContext so 3D, WARP and CPU paths never pay GPU costs.</summary>
        private static bool SpectrumLayerPlanArmed(int rx, bool draw3DHistory, bool liveCustomFill,
            bool live3DMapping, bool liveUseColormap, bool liveUseWaterfallSync,
            int W, int H, int nDecimatedWidth, int localDecimation,
            ID2D1Brush fillBrush, ID2D1Brush lineBrush, ID2D1Brush fillPeaksBrush)
        {
            if (_specLayerFailed) return false;
            if (!GpuMeshEnabled || ForceCPURendering || m_eRenderPath != DXRenderPath.Hardware) return false;
            if (_device == null || !_bDX2Setup || _paused_display) return false;
            if (draw3DHistory || liveCustomFill || live3DMapping || liveUseColormap || liveUseWaterfallSync) return false;
            if (_b3DMeshDrewFrame || GpuMesh3DOwnerRX == rx) return false;
            if (W <= 0 || H <= 0 || nDecimatedWidth < 2 || localDecimation < 1) return false;
            if (!SpectrumLayerBrushesSupported(lineBrush) || !(fillPeaksBrush is ID2D1SolidColorBrush)) return false;
            if (!SpectrumLayerBrushesSupported(fillBrush)) return false;
            return true;
        }

        private static float[] PrepareSpectrumLayerLevels(int rx, int nDecimatedWidth)
        {
            try
            {
                if (nDecimatedWidth < 2) return null;
                SpecLayerState s = _specLayer[rx == 2 ? 1 : 0];
                if (s.Levels == null || s.Levels.Length < 2 * nDecimatedWidth)
                {
                    int newCap = s.Levels != null ? s.Levels.Length * 2 : 4096;
                    s.Levels = new float[Math.Max(2 * nDecimatedWidth, newCap)];
                }
                return s.Levels;
            }
            catch (Exception e)
            {
                Common.MeshDiagLog("GPU 2D spectrum layer: level buffer allocation failed - " + e.Message);
                return null;
            }
        }

        /// <summary>Renders fill + peak-hold + trace into the pane's offscreen GPU layer on a
        /// private deferred context, submits it with ExecuteCommandList(restoreContextState: true)
        /// so D2D's immediate-context state and open BeginDraw session are untouched, and composites
        /// it with one DrawBitmap before glow. Returns false on any failure, latching off for this device.</summary>
        private static bool TryRenderAndBlitSpectrumLayer(int rx, float[] levels, int nDecimatedWidth,
            int nVerticalShift, int W, int H, int localDecimation, float lineWidth, bool panFill, int peakMode,
            ID2D1Brush fillBrush, ID2D1Brush lineBrush, ID2D1Brush fillPeaksBrush,
            bool draw3DHistory, bool liveCustomFill, bool live3DMapping, bool liveUseColormap, bool liveUseWaterfallSync)
        {
            // Managed guards first - never touch _device or dc before these pass.
            if (_specLayerFailed) return false;
            if (!GpuMeshEnabled || ForceCPURendering || m_eRenderPath != DXRenderPath.Hardware) return false;
            if (_device == null || !_bDX2Setup || _paused_display || _d2dRenderTarget == null) return false;
            if (draw3DHistory || liveCustomFill || live3DMapping || liveUseColormap || liveUseWaterfallSync || _b3DMeshDrewFrame)
            {
                if (!_specLayer3DGuardLogged)
                {
                    _specLayer3DGuardLogged = true;
                    Common.MeshDiagLog("GPU 2D spectrum layer: refused on non-plain-2D pane - keeping D2D strokes");
                }
                return false;
            }
            if (levels == null || levels.Length < 2 * nDecimatedWidth || nDecimatedWidth < 2 || W <= 0 || H <= 0 || localDecimation < 1)
                return false;
            if (!SpectrumLayerBrushesSupported(fillBrush) || !SpectrumLayerBrushesSupported(lineBrush) || !(fillPeaksBrush is ID2D1SolidColorBrush))
                return false;

            int slot = rx == 2 ? 1 : 0;
            try
            {
                if (!BuildSpectrumLayerPipeline(_device))
                {
                    _specLayerFailed = true;
                    return false;
                }
                if (!EnsureSpecLayerSheet(_device, slot, W, H, nDecimatedWidth))
                {
                    _specLayerFailed = true;
                    return false;
                }

                SpecLayerState s = _specLayer[slot];
                ID3D11DeviceContext dc = _specLayerDeferred;

                // Uploads recorded into this command list before the draw (Ramdor pattern).
                unsafe
                {
                    fixed (float* src = levels)
                    {
                        dc.UpdateSubresource((ID3D11Resource)s.LevelsTex, 0u, null, (IntPtr)src,
                            (uint)(nDecimatedWidth * 2 * sizeof(float)), 0u);
                    }
                }

                if (!EnsureAndUploadSpectrumLayerLut(dc, s, nVerticalShift, H, fillBrush, lineBrush))
                {
                    ReleaseSpectrumLayerDeviceObjects();
                    _specLayerFailed = true;
                    Common.LogString("GPU 2D spectrum layer: LUT build/upload failed - latching off");
                    return false;
                }

                Vector4 peakColour = SpecLayerVec(((ID2D1SolidColorBrush)fillPeaksBrush).Color);
                var cb = new SpecLayerConstants
                {
                    Pane = new Vector4(W, H, nDecimatedWidth, localDecimation),
                    Style = new Vector4(lineWidth,
                        _d2dRenderTarget.AntialiasMode == AntialiasMode.PerPrimitive ? 1f : 0f,
                        panFill ? 1f : 0f,
                        peakMode),
                    PeakColour = peakColour,
                };
                dc.UpdateSubresource(in cb, _specLayerCB, 0u, 0u, 0u, null);

                dc.OMSetRenderTargets(new[] { s.LayerRTV }, null);
                dc.ClearRenderTargetView(s.LayerRTV, new Color4(0f, 0f, 0f, 0f));
                dc.OMSetBlendState(_specLayerBlend);
                dc.RSSetState(_specLayerRS);
                dc.RSSetScissorRects(new[] { new Vortice.RawRect(0, 0, W, H) });
                dc.RSSetViewport(new Viewport(0f, 0f, (float)W, (float)H));
                dc.IASetInputLayout(null);
                dc.IASetPrimitiveTopology(Vortice.Direct3D.PrimitiveTopology.TriangleStrip);
                dc.VSSetShader(_specLayerVS);
                dc.VSSetConstantBuffer(0, _specLayerCB);
                dc.VSSetShaderResource(0, s.LevelsSRV);
                dc.PSSetShader(_specLayerPS);
                dc.PSSetConstantBuffer(0, _specLayerCB);
                dc.PSSetShaderResource(1, s.LutSRV);
                dc.DrawInstanced(4u, (uint)nDecimatedWidth * 3u, 0u, 0u);

                // Never call _d2dRenderTarget.Flush() here: DrawPanadapterDX2D runs inside D2D's
                // BeginDraw/EndDraw and Flush throws D2DERR_WRONG_STATE (0x88990001). Executing
                // with restoreContextState: true saves and restores all immediate-context state.
                using (ID3D11CommandList batch = dc.FinishCommandList(false))
                {
                    _device.ImmediateContext.ExecuteCommandList(batch, (SharpGen.Runtime.RawBool)true);
                }

                // The panadapter's pixel-centre (+0.5) offset is already included in the VS positions.
                Matrix3x2 transform = _d2dRenderTarget.Transform;
                try
                {
                    _d2dRenderTarget.Transform = Matrix3x2.Identity;
                    _d2dRenderTarget.DrawBitmap(s.LayerBitmap,
                        new Rect(0f, nVerticalShift, W, H),
                        1f, BitmapInterpolationMode.NearestNeighbor, null);
                }
                finally
                {
                    _d2dRenderTarget.Transform = transform;
                }

                if (!_specLayerLoggedActive)
                {
                    _specLayerLoggedActive = true;
                    Common.LogString("GPU 2D spectrum layer active (" + nDecimatedWidth + " cols, unified fill/peak/trace)");
                    Common.MeshDiagLog("GPU 2D spectrum layer active (" + nDecimatedWidth + " cols, unified fill/peak/trace)");
                }
                if (!_specLayerSlotLogged[slot])
                {
                    _specLayerSlotLogged[slot] = true;
                    Common.LogString("GPU 2D spectrum layer diag: rx" + rx + " render OK shift=" + nVerticalShift +
                        " H=" + H + " W=" + W + " cols=" + nDecimatedWidth + " fill=" + panFill +
                        " peakMode=" + peakMode);
                }
                return true;
            }
            catch (Exception e)
            {
                Common.LogString("GPU 2D spectrum layer: render failed - latching off and falling back to D2D: " + e);
                Common.MeshDiagLog("GPU 2D spectrum layer: render failed - latching off and falling back to D2D : " + e.Message);
                ReleaseSpectrumLayerDeviceObjects();
                _specLayerFailed = true;
                return false;
            }
        }

        /// <summary>One-frame Classic D2D replay from the already-collected level positions when
        /// the GPU pass planned to draw but returned false. Keeps zero trace frames dropped while
        /// the failure latch prevents further GPU attempts. Glow draws right after via glowSegs.</summary>
        private static void DrawSpectrumLayerFallbackD2D(ID2D1RenderTarget rt, float[] lv, int count,
            int localDecimation, int nVerticalShift, int H, bool panFill,
            bool bSpectralPeakHold, bool bActivePeakFill, float lineWidth,
            ID2D1Brush fillBrush, ID2D1Brush lineBrush, ID2D1Brush fillPeaksBrush,
            Vector2 initialPreviousPoint, Vector2 initialOldPeakPoint)
        {
            Vector2 previousPoint = initialPreviousPoint;
            Vector2 oldPeakPoint = initialOldPeakPoint;
            Vector2 lastIgnoredPoint = Vector2.Zero;
            bool bIgnoringPoints = false;

            for (int i = 0; i < count; i++)
            {
                float x = i * localDecimation;
                Vector2 point = new Vector2(x, lv[2 * i] + nVerticalShift);
                Vector2 spectralPeakPoint = new Vector2(x, lv[2 * i + 1] + nVerticalShift);

                if (panFill)
                    rt.DrawLine(new Vector2(x, nVerticalShift + H), point, fillBrush, localDecimation);

                if (bSpectralPeakHold)
                {
                    if (bActivePeakFill)
                    {
                        rt.DrawLine(point, spectralPeakPoint, fillPeaksBrush, localDecimation);
                    }
                    else
                    {
                        rt.DrawLine(oldPeakPoint, spectralPeakPoint, fillPeaksBrush, lineWidth);
                        oldPeakPoint = spectralPeakPoint;
                    }
                }

                bool isInteriorDuplicate = (i > 0 && i < count - 1) && point.Y == previousPoint.Y;
                if (isInteriorDuplicate)
                {
                    lastIgnoredPoint = point;
                    bIgnoringPoints = true;
                    continue;
                }

                if (bIgnoringPoints)
                {
                    rt.DrawLine(previousPoint, lastIgnoredPoint, lineBrush, lineWidth);
                    previousPoint = lastIgnoredPoint;
                    bIgnoringPoints = false;
                }
                rt.DrawLine(previousPoint, point, lineBrush, lineWidth);
                previousPoint = point;
            }
        }

        #endregion
    }
}
