// Tier 3 extension - GPU mesh waterfall
//
// Moves the waterfall surface off the D2D bitmap-scroll path onto a Direct3D11
// ring texture rendered straight into the shared swapchain backbuffer BEFORE the
// D2D frame begins (same pattern as Display.Pan3DMesh.cs). The D2D bitmap path in
// DrawWaterfallDX2D stays untouched and remains the permanent fallback (GPU
// fallback rule 1).
//
// Visual contract: PIXEL-IDENTICAL to the D2D path. Row colours are still baked
// on the CPU by the existing scheme switch (Custom/enhanced/... unchanged); this
// module only replaces storage + scrolling + presentation:
//   - per rx a W x rows B8G8R8A8_UNorm default-usage ring texture holds the
//     history; one row is appended per waterfall line via a small staging texture
//     + CopySubresourceRegion (replaces CreateBitmap + two full-height
//     CopyFromBitmap scrolls + CopyFromMemory every line)
//   - horizontal tuning anchoring replicates prepareWaterfallBitmapShift exactly:
//     a cumulative pixel-shift counter advances by the same wholeShift the D2D
//     path applies; each stored row remembers the counter value at write time and
//     the shader re-derives the source column per row, so old content stays
//     anchored to RF frequency and exposed strips render empty (identical to the
//     clear strips of the scroll path). Smear mode falls out naturally: the shift
//     output is always 0 there so the counter never advances.
//   - presentation is one textured quad per visible pane; the pixel shader does
//     the ring lookup, per-row anchoring and opacity (premultiplied output so the
//     AlphaBlend state composites as SourceOver, matching DrawBitmap opacity).
//
// Dispatch/lifecycle:
//   - DrawWaterfallDX2D captures per-pane geometry every frame (one-frame latency,
//     same as CaptureMeshFrameParams) and hands freshly built rows to
//     WaterfallMeshCommitLine when the master GPU mesh toggle is on and the render
//     path is Hardware (Force CPU / WARP automatically disables all mesh paths).
//   - RenderGpuWaterfall() presents captured panes pre-BeginDraw, sharing the
//     backdrop ownership protocol with the 3D mesh pass via EnsureGpuBackdrop().
//   - Any failure tears the ring down and returns false; the caller runs the D2D
//     scroll code for that line and re-owns presentation seamlessly.
using System;
// Third-party: GPU interop via Vortice.Windows (MIT License, Copyright (c) Amer Koleci and Contributors).
// Full license text ships with the app (Licenses folder) and lives in the repo under Project Files\lib\licenses\.
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;
using MapMode = Vortice.Direct3D11.MapMode;
using Vector4 = System.Numerics.Vector4;
using Color = System.Drawing.Color;

namespace Thetis
{
    partial class Display
    {
        #region GPU waterfall mesh fields

        private const int WfSlotCount = 2;   // index 0 = rx1, index 1 = rx2

        private static bool _wfShadersBuilt;
        private static bool _wfMeshFailed;
        private static ID3D11VertexShader _wfVS;
        private static ID3D11PixelShader _wfPS;
        private static ID3D11InputLayout _wfIL;
        private static ID3D11Buffer _wfQuadVB;      // static unit quad
        private static ID3D11Buffer _wfQuadIB;
        private static ID3D11Buffer _wfCB;          // per-pane constants
        private static ID3D11BlendState _wfBlend;   // premultiplied SourceOver
        private static ID3D11RasterizerState _wfRS;
        private static ID3D11SamplerState _wfSampPoint;

        private struct WfRingState
        {
            public ID3D11Texture2D RowsTex;         // Width x Rows, BGRA8, default usage
            public ID3D11ShaderResourceView RowsSRV;
            public ID3D11Texture2D RowStaging;      // Width x 1 staging upload
            public ID3D11Texture2D AnchorTex;       // 1 x Rows, R32Float
            public ID3D11ShaderResourceView AnchorSRV;
            public ID3D11Texture2D AnchorStaging;   // 1 x 1 staging upload
            public int Width;                       // built dimensions
            public int Rows;
            public int Head;                        // next row to write
            public int ValidRows;                   // rows written since last clear
            public double CumAnchor;                // cumulative tuning-shift counter (px)
            public bool MeshOwnsPane;               // true while GPU path owns presentation
        }
        private static readonly WfRingState[] _wf = new WfRingState[WfSlotCount];

        /// <summary>Per-frame pane geometry captured by DrawWaterfallDX2D, consumed
        /// by the pre-BeginDraw pass of the NEXT frame.</summary>
        private struct WfPaneParams
        {
            public bool Valid;
            public float Shift, W, H;
        }
        private static readonly WfPaneParams[] _wfPane = new WfPaneParams[WfSlotCount];

        #endregion

        #region GPU waterfall mesh control

        /// <summary>Master gate: experimental GPU mesh toggle, hardware path only.
        /// Force-CPU / WARP sessions never arm any mesh path.</summary>
        private static bool WfMeshArmed
        {
            get { return GpuMeshEnabled && !_wfMeshFailed && m_eRenderPath == DXRenderPath.Hardware && _device != null && _bDX2Setup; }
        }

        /// <summary>True while the GPU ring owns presentation of this rx's pane (the
        /// D2D DrawBitmap present is skipped). Cleared automatically on any failure
        /// so the D2D path takes back over.</summary>
        private static bool WfMeshOwnsPane(int rx)
        {
            return _wf[rx == 2 ? 1 : 0].MeshOwnsPane;
        }

        private static void CaptureWaterfallPaneParams(int nVerticalShift, int W, int H, int rx)
        {
            _wfPane[rx == 2 ? 1 : 0] = new WfPaneParams
            {
                Valid = true,
                Shift = nVerticalShift,
                W = W,
                H = H,
            };
        }

        private static void ClearWaterfallPaneCaptures()
        {
            _wfPane[0].Valid = false;
            _wfPane[1].Valid = false;
        }

        #endregion

        #region GPU waterfall mesh HLSL

        private const string WF_HLSL = @"
            cbuffer WfCB : register(b0)
            {
                float4 CB_Geom;    // paneX, paneY, paneW, paneH (px)
                float4 CB_Target;  // targetW, targetH, texW, texH
                float4 CB_State;   // head, validRows, anchorNow, opacity
            };

            Texture2D WfRowsTex : register(t0);
            Texture2D WfAnchorTex : register(t1);
            SamplerState WfPointSamp : register(s0);

            struct WFOUT
            {
                float4 pos : SV_POSITION;
                float2 px : TEXCOORD0;   // pixel coords within the pane
            };

            WFOUT vs_wf(float2 uv : POSITION)
            {
                WFOUT o;
                float2 p = CB_Geom.xy + uv * CB_Geom.zw;
                o.pos = float4(p.x / CB_Target.x * 2.0 - 1.0, 1.0 - p.y / CB_Target.y * 2.0, 0.0, 1.0);
                o.px = uv * CB_Geom.zw;
                return o;
            }

            // Ring lookup: screen row -> age -> ring row; screen column -> write-time
            // column via the row's stored tuning anchor. Rows outside the valid window
            // or columns outside [0,texW) return transparent black, invisible under
            // premultiplied SourceOver - matches the cleared strips of the D2D scroll.
            // Rows are baked BGRA pixels with alpha 255, so col.a is 1 for real data.
            float4 ps_wf(WFOUT i) : SV_Target
            {
                float x = floor(i.px.x);
                float age = floor(i.px.y);          // 0 = newest line (top of pane)

                if (age >= CB_State.y) return float4(0, 0, 0, 0);

                float rr = CB_State.x - 1.0 - age;  // ring row of this age
                rr = (rr < 0.0) ? rr + CB_Target.w : rr;
                float v = (rr + 0.5) / CB_Target.w;

                float anch = WfAnchorTex.SampleLevel(WfPointSamp, float2(0.5, v), 0).r;
                float cw = x - (CB_State.z - anch); // write-time source column
                if (cw < 0.0 || cw >= CB_Target.z) return float4(0, 0, 0, 0);

                float u = (floor(cw) + 0.5) / CB_Target.z;
                float4 col = WfRowsTex.SampleLevel(WfPointSamp, float2(u, v), 0);

                float a = col.a * saturate(CB_State.w);
                return float4(col.rgb * a, a);      // premultiplied SourceOver
            }
            ";

        #endregion

        #region GPU waterfall mesh implementation

        private static void ReleaseWaterfallMeshDeviceObjects()
        {
            for (int i = 0; i < WfSlotCount; i++) ReleaseWaterfallRing(ref _wf[i]);
            _wfIL?.Dispose(); _wfIL = null;
            _wfVS?.Dispose(); _wfVS = null;
            _wfPS?.Dispose(); _wfPS = null;
            _wfQuadVB?.Dispose(); _wfQuadVB = null;
            _wfQuadIB?.Dispose(); _wfQuadIB = null;
            _wfCB?.Dispose(); _wfCB = null;
            _wfBlend?.Dispose(); _wfBlend = null;
            _wfRS?.Dispose(); _wfRS = null;
            _wfSampPoint?.Dispose(); _wfSampPoint = null;
            _wfShadersBuilt = false;
        }

        private static void ReleaseWaterfallMeshObjects()
        {
            ReleaseWaterfallMeshDeviceObjects();
            ReleaseWaterfallColourObjects();
            _wfMeshFailed = false;
        }

        internal static void ResetWaterfallMeshFailureLatch()
        {
            _wfMeshFailed = false;
        }

        private static void LatchWaterfallMeshFailure(string detail)
        {
            if (_wfMeshFailed) return;
            ReleaseWaterfallMeshDeviceObjects();
            ClearWaterfallPaneCaptures();
            _wfMeshFailed = true;
            Common.LogString("GPU waterfall mesh: " + detail + " - latching off until GPU mesh toggle or DX re-init, using D2D waterfall");
        }

        private static void ReleaseWaterfallRing(ref WfRingState r)
        {
            r.RowsSRV?.Dispose();
            r.RowsTex?.Dispose();
            r.RowStaging?.Dispose();
            r.AnchorSRV?.Dispose();
            r.AnchorTex?.Dispose();
            r.AnchorStaging?.Dispose();
            r.RowsTex = null; r.RowsSRV = null; r.RowStaging = null;
            r.AnchorTex = null; r.AnchorSRV = null; r.AnchorStaging = null;
            r.Width = 0; r.Rows = 0;
            r.Head = 0; r.ValidRows = 0;
            r.CumAnchor = 0;
            r.MeshOwnsPane = false;
        }

        private static bool BuildWaterfallPipeline(ID3D11Device device)
        {
            if (_wfMeshFailed) return false;
            if (_wfShadersBuilt) return true;
            try
            {
                byte[] vsBytes = Vortice.D3DCompiler.Compiler.Compile(WF_HLSL, "vs_wf", "waterfallmesh.hlsl", "vs_5_0",
                    Vortice.D3DCompiler.ShaderFlags.None, Vortice.D3DCompiler.EffectFlags.None).ToArray();
                byte[] psBytes = Vortice.D3DCompiler.Compiler.Compile(WF_HLSL, "ps_wf", "waterfallmesh.hlsl", "ps_5_0",
                    Vortice.D3DCompiler.ShaderFlags.None, Vortice.D3DCompiler.EffectFlags.None).ToArray();
                _wfVS = device.CreateVertexShader(vsBytes, null);
                _wfPS = device.CreatePixelShader(psBytes);
                _wfIL = device.CreateInputLayout(new Vortice.Direct3D11.InputElementDescription[]
                {
                    new Vortice.Direct3D11.InputElementDescription("POSITION", 0, Format.R32G32_Float, 0, 0),
                }, vsBytes);

                float[] quad = new float[] { 0f, 0f, 1f, 0f, 0f, 1f, 1f, 1f };
                uint[] idx = new uint[] { 0, 1, 2, 2, 1, 3 };
                _wfQuadVB = device.CreateBuffer(quad, new BufferDescription(
                    (uint)(quad.Length * sizeof(float)), BindFlags.VertexBuffer, ResourceUsage.Immutable));
                _wfQuadIB = device.CreateBuffer(idx, new BufferDescription(
                    (uint)(idx.Length * sizeof(uint)), BindFlags.IndexBuffer, ResourceUsage.Immutable));

                _wfCB = device.CreateBuffer(new BufferDescription(48, BindFlags.ConstantBuffer, ResourceUsage.Dynamic, CpuAccessFlags.Write));
                _wfBlend = device.CreateBlendState(Vortice.Direct3D11.BlendDescription.AlphaBlend);
                _wfRS = device.CreateRasterizerState(new Vortice.Direct3D11.RasterizerDescription(CullMode.None, Vortice.Direct3D11.FillMode.Solid));
                _wfSampPoint = device.CreateSamplerState(new SamplerDescription(
                    Vortice.Direct3D11.Filter.MinMagMipPoint, TextureAddressMode.Clamp, TextureAddressMode.Clamp, TextureAddressMode.Clamp));

                _wfShadersBuilt = true;
                return true;
            }
            catch (Exception e)
            {
                Common.MeshDiagLog("GPU waterfall mesh: pipeline build failed - " + e.Message);
                LatchWaterfallMeshFailure("pipeline build failed: " + e);
                return false;
            }
        }

        /// <summary>Builds (or rebuilds on dimension change) the ring textures for a
        /// slot. Rebuild clears history - same as a width-change clear on the D2D
        /// path; height-only changes are handled by rebuilding too (the D2D path
        /// stretches stale content instead, mesh starts fresh).</summary>
        private static bool EnsureWaterfallRing(ID3D11Device device, int slot, int width, int rows)
        {
            if (_wfMeshFailed) return false;
            ref WfRingState r = ref _wf[slot];
            if (r.RowsTex != null && r.Width == width && r.Rows == rows) return true;

            try
            {
                ReleaseWaterfallRing(ref r);

                r.RowsTex = device.CreateTexture2D(new Texture2DDescription()
                {
                    Width = (uint)width,
                    Height = (uint)rows,
                    MipLevels = 1,
                    ArraySize = 1,
                    Format = Format.B8G8R8A8_UNorm,
                    SampleDescription = new SampleDescription(1, 0),
                    Usage = ResourceUsage.Default,
                    BindFlags = BindFlags.ShaderResource,
                });
                r.RowsSRV = device.CreateShaderResourceView(r.RowsTex);

                r.RowStaging = device.CreateTexture2D(new Texture2DDescription()
                {
                    Width = (uint)width,
                    Height = 1,
                    MipLevels = 1,
                    ArraySize = 1,
                    Format = Format.B8G8R8A8_UNorm,
                    SampleDescription = new SampleDescription(1, 0),
                    Usage = ResourceUsage.Staging,
                    CPUAccessFlags = CpuAccessFlags.Write,
                });

                r.AnchorTex = device.CreateTexture2D(new Texture2DDescription()
                {
                    Width = 1,
                    Height = (uint)rows,
                    MipLevels = 1,
                    ArraySize = 1,
                    Format = Format.R32_Float,
                    SampleDescription = new SampleDescription(1, 0),
                    Usage = ResourceUsage.Default,
                    BindFlags = BindFlags.ShaderResource,
                });
                r.AnchorSRV = device.CreateShaderResourceView(r.AnchorTex);

                r.AnchorStaging = device.CreateTexture2D(new Texture2DDescription()
                {
                    Width = 1,
                    Height = 1,
                    MipLevels = 1,
                    ArraySize = 1,
                    Format = Format.R32_Float,
                    SampleDescription = new SampleDescription(1, 0),
                    Usage = ResourceUsage.Staging,
                    CPUAccessFlags = CpuAccessFlags.Write,
                });

                r.Width = width;
                r.Rows = rows;
                r.Head = 0;
                r.ValidRows = 0;
                r.CumAnchor = 0;
                return true;
            }
            catch (Exception e)
            {
                Common.MeshDiagLog("GPU waterfall mesh: ring build failed (" + width + "x" + rows + ") - " + e.Message);
                LatchWaterfallMeshFailure("ring build (" + width + "x" + rows + ") failed: " + e);
                return false;
            }
        }

        private struct WfConstants
        {
            public float PaneX, PaneY, PaneW, PaneH;    // 0-15
            public float TargetW, TargetH, TexW, TexH;  // 16-31
            public float Head, ValidRows, AnchorNow, Opacity; // 32-47
        }

        /// <summary>
        /// Hands one freshly coloured waterfall line to the GPU ring. Called from
        /// DrawWaterfallDX2D INSTEAD of the D2D bitmap scroll when armed; returns
        /// false (caller then runs the D2D code) whenever anything is off. The GPU
        /// path takes over presentation of the pane with the FIRST committed row;
        /// hold frames (addRow=false) are handled internally once it owns the pane.
        /// </summary>
        /// <param name="row">BGRA bytes, W*4 long, exactly as built for CopyFromMemory</param>
        /// <param name="paneRows">ring height for this pane = H - 20</param>
        /// <param name="addRow">false = tuning-settle hold: advance anchors only</param>
        /// <param name="shiftPixels">wholeShift from prepareWaterfallBitmapShift</param>
        /// <param name="clearExisting">width-change/full-clear request from same</param>
        private static bool WaterfallMeshCommitLine(int rx, byte[] row, int paneRows, bool addRow, int shiftPixels, bool clearExisting)
        {
            if (!WfMeshArmed) { SetOwns(rx, false); return false; }

            int slot = rx == 2 ? 1 : 0;
            try
            {
                ID3D11DeviceContext dc = _device.ImmediateContext;
                if (!BuildWaterfallPipeline(_device)) { SetOwns(rx, false); return false; }

                ref WfRingState r = ref _wf[slot];
                int width = row.Length / 4;

                // anchor bookkeeping first - mirrors the order the D2D path applies:
                // clear wipes history, shifts re-anchor existing content, then the new
                // row is written under the post-shift counter value
                if (clearExisting)
                {
                    r.ValidRows = 0;
                    r.CumAnchor = 0;
                }
                else
                {
                    r.CumAnchor += shiftPixels;
                }

                if (!EnsureWaterfallRing(_device, slot, width, Math.Max(2, paneRows)))
                {
                    SetOwns(rx, false);
                    return false;
                }

                if (addRow)
                {
                    UploadRow(dc, ref r, row);
                    UploadAnchor(dc, ref r, (float)r.CumAnchor, r.Head);
                    r.Head = (r.Head + 1) % r.Rows;
                    if (r.ValidRows < r.Rows) r.ValidRows++;
                    r.MeshOwnsPane = true;   // GPU owns presentation from here on
                }

                return r.MeshOwnsPane;
            }
            catch (Exception e)
            {
                Common.MeshDiagLog("GPU waterfall mesh: commit failed - falling back to D2D : " + e.Message);
                ReleaseWaterfallRing(ref _wf[slot]);
                SetOwns(rx, false);
                return false;
            }
        }

        private static void SetOwns(int rx, bool owns)
        {
            _wf[rx == 2 ? 1 : 0].MeshOwnsPane = owns;
        }

        private static void UploadRow(ID3D11DeviceContext dc, ref WfRingState r, byte[] row)
        {
            MappedSubresource m = dc.Map(r.RowStaging, 0, MapMode.Write, Vortice.Direct3D11.MapFlags.None);
            unsafe
            {
                fixed (byte* src = row)
                {
                    uint bytes = (uint)row.Length;
                    Buffer.MemoryCopy(src, (void*)m.DataPointer, bytes, bytes);
                }
            }
            dc.Unmap((ID3D11Resource)r.RowStaging, 0);
            dc.CopySubresourceRegion((ID3D11Resource)r.RowsTex, 0, 0u, (uint)r.Head, 0u, (ID3D11Resource)r.RowStaging, 0, null);
        }

        private static void UploadAnchor(ID3D11DeviceContext dc, ref WfRingState r, float anchor, int ringRow)
        {
            MappedSubresource m = dc.Map(r.AnchorStaging, 0, MapMode.Write, Vortice.Direct3D11.MapFlags.None);
            unsafe { System.Runtime.CompilerServices.Unsafe.Write<float>((void*)m.DataPointer, anchor); }
            dc.Unmap((ID3D11Resource)r.AnchorStaging, 0);
            dc.CopySubresourceRegion((ID3D11Resource)r.AnchorTex, 0, 0u, (uint)ringRow, 0u, (ID3D11Resource)r.AnchorStaging, 0, null);
        }

        /// <summary>
        /// Pre-BeginDraw pass: renders every captured waterfall pane into the
        /// swapchain backbuffer. Returns true when at least one pane was drawn (the
        /// frame must then skip the D2D global clear/background block). Runs under
        /// _objDX2Lock alongside RenderGpuMesh3D().
        /// </summary>
        private static bool RenderGpuWaterfall()
        {
            if (!WfMeshArmed) return false;
            if (_paused_display) return false;

            bool drew = false;
            try
            {
                for (int slot = 0; slot < WfSlotCount; slot++)
                {
                    if (!_wfPane[slot].Valid) continue;
                    if (!RenderWaterfallPane(slot)) continue;
                    drew = true;
                }

                if (_wfMeshFailed) return false;

                if (drew)
                {
                    _device.ImmediateContext.Flush();
                    if (!_wfLoggedActive)
                    {
                        _wfLoggedActive = true;
                        Common.MeshDiagLog("GPU waterfall mesh active");
                    }
                }
                return drew;
            }
            catch (Exception e)
            {
                Common.MeshDiagLog("GPU waterfall mesh: render failed - falling back to D2D bitmap : " + e.Message);
                LatchWaterfallMeshFailure("render failed: " + e);
                return false;
            }
        }

        private static bool _wfLoggedActive;

        private static bool RenderWaterfallPane(int slot)
        {
            if (_wfMeshFailed) return false;
            WfPaneParams p = _wfPane[slot];
            ref WfRingState r = ref _wf[slot];
            if (r.RowsTex == null || r.RowsSRV == null || r.AnchorSRV == null || r.ValidRows == 0) return false;
            if (!BuildWaterfallPipeline(_device) || _wfCB == null)
            {
                r.MeshOwnsPane = false;
                LatchWaterfallMeshFailure("constant buffer _wfCB unavailable");
                return false;
            }
            if (!EnsureMeshRTV(_device)) return false;

            ID3D11DeviceContext dc = _device.ImmediateContext;

            // backdrop ownership: skin image prepass or full background clear,
            // exactly once per frame across all mesh passes
            EnsureGpuBackdrop(dc);

            float paneH = p.H - 20;   // top 20px of the pane stay with D2D, like DrawBitmap
            var cb = new WfConstants
            {
                PaneX = 0f,
                PaneY = p.Shift + 20f,
                PaneW = p.W,
                PaneH = paneH,
                TargetW = displayTargetWidth,
                TargetH = displayTargetHeight,
                TexW = r.Width,
                TexH = r.Rows,
                Head = r.Head,
                ValidRows = r.ValidRows,
                AnchorNow = (float)r.CumAnchor,
                Opacity = slot == 0 ? m_fRX1WaterfallOpacity : m_fRX2WaterfallOpacity,
            };
            MappedSubresource cbMap = dc.Map((ID3D11Resource)_wfCB, 0, MapMode.WriteDiscard, Vortice.Direct3D11.MapFlags.None);
            unsafe { System.Runtime.CompilerServices.Unsafe.Write((void*)cbMap.DataPointer, cb); }
            dc.Unmap((ID3D11Resource)_wfCB, 0);

            dc.OMSetRenderTargets(new[] { _meshRTV }, null);
            dc.IASetInputLayout(_wfIL);
            dc.IASetPrimitiveTopology(Vortice.Direct3D.PrimitiveTopology.TriangleList);
            dc.IASetVertexBuffer(0, _wfQuadVB, 8, 0);
            dc.IASetIndexBuffer(_wfQuadIB, Format.R32_UInt, 0);
            dc.VSSetShader(_wfVS);
            dc.VSSetConstantBuffer(0, _wfCB);
            dc.PSSetShader(_wfPS);
            dc.PSSetConstantBuffer(0, _wfCB);
            dc.PSSetShaderResource(0, r.RowsSRV);
            dc.PSSetShaderResource(1, r.AnchorSRV);
            dc.PSSetSamplers(0, new[] { _wfSampPoint });
            dc.OMSetBlendState(_wfBlend);
            dc.RSSetState(_wfRS);
            dc.RSSetViewport(new Viewport(0f, 0f, displayTargetWidth, displayTargetHeight));
            dc.DrawIndexed(6, 0, 0);
            return true;
        }

        #endregion

        #region GPU waterfall colour offload (Phase 3)

        // Colours one raw dBm row per commit on the GPU into a W x 1 BGRA8 render
        // target and copies it into ring row Head of RowsTex, so RenderGpuWaterfall
        // and every historical row's baked palette stay completely unchanged.
        // Recording runs on a private deferred context and is submitted with
        // ExecuteCommandList(batch, restoreContextState: true) so DrawWaterfallDX2D's
        // enclosing D2D BeginDraw/EndDraw session and immediate-context state cache
        // are untouched (same proven interop pattern as Display.SpectrumLayer.cs).

        private static bool _wfColourShadersBuilt;
        private static bool _wfColourFailed;
        private static bool _wfColourLoggedActive;
        private static ID3D11DeviceContext _wfColourDeferred;
        private static ID3D11VertexShader _wfColourVS;
        private static ID3D11PixelShader _wfColourPS;
        private static ID3D11Buffer _wfColourCB;
        private static ID3D11RasterizerState _wfColourRS;
        private static byte[] _wfCustomGradBytes;

        private struct WfColourResources
        {
            public ID3D11Texture2D BinsTex;
            public ID3D11ShaderResourceView BinsSRV;
            public int BinsWidth;
            public ID3D11Texture2D CustomGradTex;
            public ID3D11ShaderResourceView CustomGradSRV;
            public ID3D11Texture2D RowColourTex;
            public ID3D11RenderTargetView RowColourRTV;
            public int Width;
        }
        private static readonly WfColourResources[] _wfColourRes = new WfColourResources[WfSlotCount];

        private struct WfColourConstants
        {
            public Vector4 Bins;      // nDecimatedWidth, decimation, W, schemeId
            public Vector4 Levels;    // lowThreshold, highThreshold, cor (LinLogCor/LinCor), gradLast
            public Vector4 Auto;      // min_y_w3sz, max_y, 0, 0
            public Vector4 LowColour; // low_color.R/G/B (0..255), 255
        }

        internal static void ResetWaterfallColourFailureLatch()
        {
            _wfColourFailed = false;
        }

        private static bool WfSchemeSupportedOnGpuColour(ColorScheme scheme)
        {
            switch (scheme)
            {
                case ColorScheme.Custom:
                case ColorScheme.enhanced:
                case ColorScheme.SPECTRAN:
                case ColorScheme.BLACKWHITE:
                case ColorScheme.LinLog:
                case ColorScheme.LinRad:
                case ColorScheme.LinAuto:
                    return true;
                default:
                    return false;
            }
        }

        // Mirrors the CPU colour switch's waterfall_minimum side effect: only these
        // schemes compute it in-loop; Custom's switch `break` skips it when !_grad_ok.
        private static bool WfSchemeComputesWaterfallMinimum(ColorScheme scheme, bool localMox, int rx)
        {
            if (scheme == ColorScheme.Custom)
            {
                return localMox ? _tx_waterfall_grad_ok : (rx == 1 ? _rx1_waterfall_grad_ok : _rx2_waterfall_grad_ok);
            }
            return scheme == ColorScheme.enhanced || scheme == ColorScheme.SPECTRAN ||
                   scheme == ColorScheme.BLACKWHITE || scheme == ColorScheme.LinLog ||
                   scheme == ColorScheme.LinRad;
        }

        private static void ReleaseWaterfallColourSlot(ref WfColourResources c)
        {
            c.BinsSRV?.Dispose();
            c.BinsTex?.Dispose();
            c.CustomGradSRV?.Dispose();
            c.CustomGradTex?.Dispose();
            c.RowColourRTV?.Dispose();
            c.RowColourTex?.Dispose();
            c.BinsSRV = null; c.BinsTex = null; c.BinsWidth = 0;
            c.CustomGradSRV = null; c.CustomGradTex = null;
            c.RowColourRTV = null; c.RowColourTex = null; c.Width = 0;
        }

        private static void ReleaseWaterfallColourDeviceObjects()
        {
            for (int i = 0; i < WfSlotCount; i++) ReleaseWaterfallColourSlot(ref _wfColourRes[i]);
            _wfColourDeferred?.Dispose(); _wfColourDeferred = null;
            _wfColourVS?.Dispose(); _wfColourVS = null;
            _wfColourPS?.Dispose(); _wfColourPS = null;
            _wfColourCB?.Dispose(); _wfColourCB = null;
            _wfColourRS?.Dispose(); _wfColourRS = null;
            _wfColourShadersBuilt = false;
        }

        private static void ReleaseWaterfallColourObjects()
        {
            ReleaseWaterfallColourDeviceObjects();
            _wfColourFailed = false;
            _wfColourLoggedActive = false;
        }

        private const string WF_COLOUR_HLSL = @"
            cbuffer WfColourCB : register(b0)
            {
                float4 CB_Bins;      // x: nDecimatedWidth, y: decimation, z: W, w: schemeId
                float4 CB_Levels;    // x: low_threshold, y: high_threshold, z: cor, w: gradLast
                float4 CB_Auto;      // x: min_y_w3sz, y: max_y, z: 0, w: 0
                float4 CB_LowColor;  // x: low_color.R, y: low_color.G, z: low_color.B (0..255)
            };

            Texture2D WfBinsTex : register(t0);       // R32_Float
            Texture2D WfCustomGradTex : register(t1); // R8G8B8A8_UNorm

            struct WFCOLOUROUT
            {
                float4 pos : SV_POSITION;
            };

            WFCOLOUROUT vs_wf_colour(uint vid : SV_VertexID)
            {
                WFCOLOUROUT o;
                float2 uv = float2((vid << 1) & 2, vid & 2);
                o.pos = float4(uv.x * 2.0 - 1.0, 1.0 - uv.y * 2.0, 0.0, 1.0);
                return o;
            }

            float3 wfPalette23(float p, float scale)
            {
                if (p < scale / 23.0f) return float3(0, 0, 0);
                else if (p < (2.0f * scale) / 23.0f) return float3(32, 0, 0);
                else if (p < (3.0f * scale) / 23.0f) return float3(64, 0, 0);
                else if (p < (4.0f * scale) / 23.0f) return float3(96, 0, 0);
                else if (p < (5.0f * scale) / 23.0f) return float3(104, 40, 0);
                else if (p < (6.0f * scale) / 23.0f) return float3(112, 60, 0);
                else if (p < (7.0f * scale) / 23.0f) return float3(116, 88, 0);
                else if (p < (8.0f * scale) / 23.0f) return float3(92, 112, 0);
                else if (p < (9.0f * scale) / 23.0f) return float3(80, 132, 0);
                else if (p < (10.0f * scale) / 23.0f) return float3(20, 140, 0);
                else if (p < (11.0f * scale) / 23.0f) return float3(0, 160, 40);
                else if (p < (12.0f * scale) / 23.0f) return float3(0, 160, 120);
                else if (p < (13.0f * scale) / 23.0f) return float3(0, 140, 148);
                else if (p < (14.0f * scale) / 23.0f) return float3(0, 132, 192);
                else if (p < (15.0f * scale) / 23.0f) return float3(0, 112, 200);
                else if (p < (16.0f * scale) / 23.0f) return float3(0, 88, 208);
                else if (p < (17.0f * scale) / 23.0f) return float3(0, 60, 232);
                else if (p < (18.0f * scale) / 23.0f) return float3(0, 40, 252);
                else if (p < (19.0f * scale) / 23.0f) return float3(80, 80, 252);
                else if (p < (20.0f * scale) / 23.0f) return float3(124, 124, 252);
                else if (p < (21.0f * scale) / 23.0f) return float3(172, 172, 252);
                else if (p >= (21.0f * scale) / 23.0f) return float3(252, 252, 252);
                else return float3(0, 0, 0);
            }

            float4 wfNormBGRA(float r, float g, float b)
            {
                return float4(r / 255.0f, g / 255.0f, b / 255.0f, 1.0f);
            }

            // Matches CPU #289 quirk for LinLog/LinRad/LinAuto: row[0]=R, row[2]=B in
            // BGRA memory means Blue channel = R intensity, Red channel = B intensity.
            float4 wfNormReversedRGB(float r, float g, float b)
            {
                return float4(b / 255.0f, g / 255.0f, r / 255.0f, 1.0f);
            }

            float4 ps_wf_colour(WFCOLOUROUT i) : SV_Target
            {
                int nCols = (int)CB_Bins.x;
                int decim = (int)CB_Bins.y;
                int W = (int)CB_Bins.z;
                int scheme = (int)CB_Bins.w;
                if (decim < 1) decim = 1;

                int px = (int)i.pos.x;
                // Trailing pixels past nDecimatedWidth*decim stay zeroed (alpha 0) on CPU.
                if (px >= nCols * decim) return float4(0, 0, 0, 0);

                int bin = px / decim;
                float v = WfBinsTex.Load(int3(bin, 0, 0)).r;
                float low = CB_Levels.x;
                float high = CB_Levels.y;
                float cor = CB_Levels.z;
                int gradLast = (int)CB_Levels.w;
                float range = high - low;

                if (scheme == 8) // Custom
                {
                    int perc;
                    if (v <= low) perc = 0;
                    else if (v >= high) perc = gradLast;
                    else
                    {
                        float overall_percent = (v - low) / range;
                        perc = (int)(overall_percent * (float)gradLast);
                        if (perc < 0) perc = 0; else if (perc > gradLast) perc = gradLast;
                    }
                    float4 gc = WfCustomGradTex.Load(int3(perc, 0, 0));
                    return float4(gc.r, gc.g, gc.b, 1.0f);
                }
                else if (scheme == 1) // enhanced
                {
                    float lowR = CB_LowColor.x, lowG = CB_LowColor.y, lowB = CB_LowColor.z;
                    if (v <= low) return wfNormBGRA(lowR, lowG, lowB);
                    else if (v >= high) return wfNormBGRA(192, 124, 255);
                    float offset = v - low;
                    float overall_percent = offset / range;
                    float r, g, b;
                    if (overall_percent < (2.0f / 9.0f))
                    {
                        float local_percent = overall_percent / (2.0f / 9.0f);
                        r = (int)((1.0f - local_percent) * lowR);
                        g = (int)((1.0f - local_percent) * lowG);
                        b = (int)(lowB + local_percent * (255.0f - lowB));
                    }
                    else if (overall_percent < (3.0f / 9.0f))
                    {
                        float local_percent = (overall_percent - (2.0f / 9.0f)) / (1.0f / 9.0f);
                        r = 0; g = (int)(local_percent * 255.0f); b = 255;
                    }
                    else if (overall_percent < (4.0f / 9.0f))
                    {
                        float local_percent = (overall_percent - (3.0f / 9.0f)) / (1.0f / 9.0f);
                        r = 0; g = 255; b = (int)((1.0f - local_percent) * 255.0f);
                    }
                    else if (overall_percent < (5.0f / 9.0f))
                    {
                        float local_percent = (overall_percent - (4.0f / 9.0f)) / (1.0f / 9.0f);
                        r = (int)(local_percent * 255.0f); g = 255; b = 0;
                    }
                    else if (overall_percent < (7.0f / 9.0f))
                    {
                        float local_percent = (overall_percent - (5.0f / 9.0f)) / (2.0f / 9.0f);
                        r = 255; g = (int)((1.0f - local_percent) * 255.0f); b = 0;
                    }
                    else if (overall_percent < (8.0f / 9.0f))
                    {
                        float local_percent = (overall_percent - (7.0f / 9.0f)) / (1.0f / 9.0f);
                        r = 255; g = 0; b = (int)(local_percent * 255.0f);
                    }
                    else
                    {
                        float local_percent = (overall_percent - (8.0f / 9.0f)) / (1.0f / 9.0f);
                        r = (int)((0.75f + 0.25f * (1.0f - local_percent)) * 255.0f);
                        g = (int)(local_percent * 255.0f * 0.5f);
                        b = 255;
                    }
                    return wfNormBGRA(r, g, b);
                }
                else if (scheme == 2) // SPECTRAN
                {
                    if (v <= low) return wfNormBGRA(0, 0, 0);
                    else if (v >= high) return wfNormBGRA(240, 240, 240);
                    float offset = v - low;
                    float local_percent = (100.0f * offset) / range;
                    float r = 0, g = 0, b = 0;
                    if (local_percent < 51.0f)
                    {
                        r = 0; g = 0; b = (int)local_percent * 5;
                    }
                    else if (local_percent < 66.0f)
                    {
                        r = (int)(local_percent - 50.0f) * 2; g = r; b = 255;
                    }
                    else if (local_percent < 77.0f)
                    {
                        r = (int)(local_percent - 50.0f) * 3; g = r; b = 255;
                    }
                    else if (local_percent < 88.0f)
                    {
                        r = (int)(local_percent - 50.0f) * 4; g = r; b = 255;
                    }
                    else if (local_percent < 99.0f)
                    {
                        r = (int)(local_percent - 50.0f) * 5; g = r; b = 255;
                    }
                    else
                    {
                        // CPU carries previous pixel's RGB in [99,100); use its boundary value.
                        r = 245; g = 245; b = 255;
                    }
                    return wfNormBGRA(r, g, b);
                }
                else if (scheme == 3) // BLACKWHITE
                {
                    if (v <= low) return wfNormBGRA(0, 0, 0);
                    else if (v >= high) return wfNormBGRA(255, 255, 255);
                    float local_percent = (100.0f * (v - low)) / range;
                    float val = (int)((local_percent / 100.0f) * 255.0f);
                    return wfNormBGRA(val, val, val);
                }
                else if (scheme == 4) // LinLog
                {
                    if (v <= low) return wfNormReversedRGB(0, 0, 0);
                    else if (v >= high) return wfNormReversedRGB(252, 252, 252);
                    float offset = v - low + cor;
                    float overall_percent = (1024.0f * offset) / range;
                    if (overall_percent == 0.0f) overall_percent = 0.001f;
                    float log_fract = 3.01029992f; // (float)Math.Log10(1024.0), bit-exact with CPU
                    float lp = log10(overall_percent);
                    float3 c = wfPalette23(lp, log_fract);
                    return wfNormReversedRGB(c.x, c.y, c.z);
                }
                else if (scheme == 5) // LinRad
                {
                    if (v <= low) return wfNormReversedRGB(0, 0, 0);
                    else if (v >= high) return wfNormReversedRGB(252, 252, 252);
                    float offset = v - low + cor;
                    float overall_percent = offset / range;
                    float3 c = wfPalette23(overall_percent, 1.0f);
                    return wfNormReversedRGB(c.x, c.y, c.z);
                }
                else // scheme == 6: LinAuto
                {
                    float dmin = CB_Auto.x - 5.0f;
                    float dmax = CB_Auto.y;
                    if (v <= dmin) return wfNormReversedRGB(0, 0, 0);
                    else if (v >= dmax) return wfNormReversedRGB(252, 252, 252);
                    float rangeA = dmax - dmin;
                    float offsetA = v - dmin;
                    float overall_percent = offsetA / rangeA;
                    float3 c = wfPalette23(overall_percent, 1.0f);
                    return wfNormReversedRGB(c.x, c.y, c.z);
                }
            }
            ";

        private static bool BuildWaterfallColourPipeline(ID3D11Device device)
        {
            if (_wfColourShadersBuilt && _wfColourDeferred != null) return true;
            if (_wfColourShadersBuilt || _wfColourDeferred != null) ReleaseWaterfallColourDeviceObjects();
            try
            {
                byte[] vsBytes = Vortice.D3DCompiler.Compiler.Compile(WF_COLOUR_HLSL, "vs_wf_colour", "waterfallcolour.hlsl", "vs_4_0",
                    Vortice.D3DCompiler.ShaderFlags.None, Vortice.D3DCompiler.EffectFlags.None).ToArray();
                byte[] psBytes = Vortice.D3DCompiler.Compiler.Compile(WF_COLOUR_HLSL, "ps_wf_colour", "waterfallcolour.hlsl", "ps_4_0",
                    Vortice.D3DCompiler.ShaderFlags.None, Vortice.D3DCompiler.EffectFlags.None).ToArray();

                _wfColourDeferred = device.CreateDeferredContext();
                _wfColourVS = device.CreateVertexShader(vsBytes, null);
                _wfColourPS = device.CreatePixelShader(psBytes);
                _wfColourCB = device.CreateBuffer(new BufferDescription(64, BindFlags.ConstantBuffer, ResourceUsage.Default, CpuAccessFlags.None));
                _wfColourRS = device.CreateRasterizerState(new RasterizerDescription(CullMode.None, Vortice.Direct3D11.FillMode.Solid)
                {
                    ScissorEnable = true,
                });

                _wfColourShadersBuilt = true;
                return true;
            }
            catch (Exception e)
            {
                Common.LogString("GPU waterfall colour: pipeline build failed - latching off: " + e);
                ReleaseWaterfallColourDeviceObjects();
                return false;
            }
        }

        private static bool EnsureWaterfallColourResources(ID3D11Device device, int slot, int width, int binsWidth, int gradWidth)
        {
            ref WfColourResources c = ref _wfColourRes[slot];
            bool gradNeeded = gradWidth > 0;
            bool gradOk = !gradNeeded || (c.CustomGradTex != null && c.CustomGradSRV != null);
            if (c.BinsTex != null && c.BinsSRV != null && c.BinsWidth == binsWidth &&
                c.RowColourTex != null && c.RowColourRTV != null && c.Width == width && gradOk)
            {
                return true;
            }

            try
            {
                ReleaseWaterfallColourSlot(ref c);

                c.BinsTex = device.CreateTexture2D(new Texture2DDescription()
                {
                    Width = (uint)binsWidth,
                    Height = 1,
                    MipLevels = 1,
                    ArraySize = 1,
                    Format = Format.R32_Float,
                    SampleDescription = new SampleDescription(1, 0),
                    Usage = ResourceUsage.Default,
                    BindFlags = BindFlags.ShaderResource,
                });
                c.BinsSRV = device.CreateShaderResourceView(c.BinsTex);
                c.BinsWidth = binsWidth;

                c.RowColourTex = device.CreateTexture2D(new Texture2DDescription()
                {
                    Width = (uint)width,
                    Height = 1,
                    MipLevels = 1,
                    ArraySize = 1,
                    Format = Format.B8G8R8A8_UNorm,
                    SampleDescription = new SampleDescription(1, 0),
                    Usage = ResourceUsage.Default,
                    BindFlags = BindFlags.RenderTarget,
                });
                c.RowColourRTV = device.CreateRenderTargetView(c.RowColourTex);
                c.Width = width;

                if (gradNeeded)
                {
                    c.CustomGradTex = device.CreateTexture2D(new Texture2DDescription()
                    {
                        Width = (uint)gradWidth,
                        Height = 1,
                        MipLevels = 1,
                        ArraySize = 1,
                        Format = Format.R8G8B8A8_UNorm,
                        SampleDescription = new SampleDescription(1, 0),
                        Usage = ResourceUsage.Default,
                        BindFlags = BindFlags.ShaderResource,
                    });
                    c.CustomGradSRV = device.CreateShaderResourceView(c.CustomGradTex);
                }
                return true;
            }
            catch (Exception e)
            {
                Common.LogString("GPU waterfall colour: resource build failed - latching off: " + e);
                ReleaseWaterfallColourSlot(ref c);
                return false;
            }
        }

        /// <summary>
        /// Colours one raw dBm row on the GPU and writes it into ring row Head, skipping
        /// the CPU per-bin colour switch and decimation replication. Returns false on
        /// unsupported scheme, guard mismatch or failure (latching colour offload off for
        /// this device on exception); caller then runs the unchanged CPU colour switch and
        /// WaterfallMeshCommitLine / D2D bitmap path for that line. Ring Head/ValidRows/
        /// CumAnchor bookkeeping only advances after GPU submission succeeds.
        /// </summary>
        private static bool WaterfallMeshCommitRawRow(int rx, ColorScheme cScheme, float[] bins, int nDecimatedWidth,
            int decimation, int W, float lowThreshold, float highThreshold, Color lowColor,
            float minYW3sz, float maxY, Color[] gradCols, bool gradOk,
            int paneRows, bool addRow, int shiftPixels, bool clearExisting)
        {
            if (!WfMeshArmed || _wfColourFailed || _device == null || _d2dRenderTarget == null) return false;
            if (!WfSchemeSupportedOnGpuColour(cScheme)) return false;
            if (cScheme == ColorScheme.Custom && (!gradOk || gradCols == null || gradCols.Length != WaterfallGradSteps)) return false;
            if (bins == null || bins.Length < nDecimatedWidth || nDecimatedWidth <= 0 || W <= 0 || decimation < 1 || paneRows <= 0) return false;

            int slot = rx == 2 ? 1 : 0;
            try
            {
                if (!BuildWaterfallColourPipeline(_device))
                {
                    _wfColourFailed = true;
                    return false;
                }
                if (!BuildWaterfallPipeline(_device))
                {
                    SetOwns(rx, false);
                    return false;
                }

                ref WfRingState r = ref _wf[slot];
                if (!EnsureWaterfallRing(_device, slot, W, Math.Max(2, paneRows)))
                {
                    SetOwns(rx, false);
                    return false;
                }

                double nextCumAnchor = clearExisting ? 0.0 : r.CumAnchor + shiftPixels;

                // Hold frames: no new ring row written; only anchor/clear bookkeeping advances.
                if (!addRow)
                {
                    if (clearExisting) r.ValidRows = 0;
                    r.CumAnchor = nextCumAnchor;
                    return r.MeshOwnsPane;
                }

                int gradWidth = cScheme == ColorScheme.Custom ? gradCols.Length : 0;
                if (!EnsureWaterfallColourResources(_device, slot, W, nDecimatedWidth, gradWidth))
                {
                    throw new InvalidOperationException("waterfall colour resource creation failed");
                }

                WfColourResources c = _wfColourRes[slot];
                ID3D11DeviceContext dc = _wfColourDeferred;

                unsafe
                {
                    fixed (float* pBins = bins)
                    {
                        dc.UpdateSubresource((ID3D11Resource)c.BinsTex, 0u, null, (IntPtr)pBins,
                            (uint)(nDecimatedWidth * sizeof(float)), 0u);
                    }

                    if (cScheme == ColorScheme.Custom)
                    {
                        if (_wfCustomGradBytes == null || _wfCustomGradBytes.Length != gradWidth * 4)
                            _wfCustomGradBytes = new byte[gradWidth * 4];
                        byte[] gbuf = _wfCustomGradBytes;
                        for (int p = 0; p < gradWidth; p++)
                        {
                            Color gc = gradCols[p];
                            int o = p * 4;
                            gbuf[o] = gc.R;
                            gbuf[o + 1] = gc.G;
                            gbuf[o + 2] = gc.B;
                            gbuf[o + 3] = 255;
                        }
                        fixed (byte* pGrad = gbuf)
                        {
                            dc.UpdateSubresource((ID3D11Resource)c.CustomGradTex, 0u, null, (IntPtr)pGrad,
                                (uint)(gradWidth * 4), 0u);
                        }
                    }
                }

                float cor = cScheme == ColorScheme.LinLog ? LinLogCor : (cScheme == ColorScheme.LinRad ? LinCor : 0f);
                var cb = new WfColourConstants
                {
                    Bins = new Vector4(nDecimatedWidth, decimation, W, (int)cScheme),
                    Levels = new Vector4(lowThreshold, highThreshold, cor, gradWidth > 0 ? gradWidth - 1 : 0),
                    Auto = new Vector4(minYW3sz, maxY, 0f, 0f),
                    LowColour = new Vector4(lowColor.R, lowColor.G, lowColor.B, 255f),
                };
                dc.UpdateSubresource(in cb, _wfColourCB, 0u, 0u, 0u, null);

                dc.OMSetRenderTargets(new[] { c.RowColourRTV }, null);
                // Default opaque blend state (BlendEnable=false, WriteMask=All). Note that
                // Vortice's parameterless new BlendDescription() defaults to WriteMask=None.
                dc.OMSetBlendState(null);
                dc.RSSetState(_wfColourRS);
                dc.RSSetScissorRects(new[] { new Vortice.RawRect(0, 0, W, 1) });
                dc.RSSetViewport(new Viewport(0f, 0f, W, 1f));
                dc.IASetInputLayout(null);
                dc.IASetPrimitiveTopology(Vortice.Direct3D.PrimitiveTopology.TriangleList);
                dc.VSSetShader(_wfColourVS);
                dc.PSSetShader(_wfColourPS);
                dc.VSSetConstantBuffer(0, _wfColourCB);
                dc.PSSetConstantBuffer(0, _wfColourCB);
                dc.PSSetShaderResource(0, c.BinsSRV);
                dc.PSSetShaderResource(1, c.CustomGradSRV);
                dc.Draw(3, 0);

                int ringRow = r.Head;
                dc.CopySubresourceRegion((ID3D11Resource)r.RowsTex, 0, 0u, (uint)ringRow, 0u, (ID3D11Resource)c.RowColourTex, 0, null);

                using (ID3D11CommandList batch = dc.FinishCommandList(false))
                {
                    _device.ImmediateContext.ExecuteCommandList(batch, (SharpGen.Runtime.RawBool)true);
                }

                UploadAnchor(_device.ImmediateContext, ref r, (float)nextCumAnchor, ringRow);

                r.CumAnchor = nextCumAnchor;
                r.Head = (r.Head + 1) % r.Rows;
                if (r.ValidRows < r.Rows) r.ValidRows++;
                r.MeshOwnsPane = true;

                if (!_wfColourLoggedActive)
                {
                    _wfColourLoggedActive = true;
                    Common.LogString("GPU waterfall colour active (raw dBm rows coloured on GPU into ring)");
                    Common.MeshDiagLog("GPU waterfall colour active");
                }
                return true;
            }
            catch (Exception e)
            {
                Common.LogString("GPU waterfall colour: commit failed - latching colour offload off, falling back to CPU colours: " + e);
                Common.MeshDiagLog("GPU waterfall colour: commit failed - falling back : " + e.Message);
                ReleaseWaterfallColourDeviceObjects();
                _wfColourFailed = true;
                return false;
            }
        }

        #endregion
    }
}
