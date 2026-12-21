using System.Text;
using Hermjoll.Benchmarks.Harness;
using Hermjoll.Native.Apps;
using Hermjoll.Native.UxShell;
using Laeradr.Isa.Model;
using Laeradr.Peripherals.Bus;
using Laeradr.Peripherals.Display;
using Laeradr.Simulator;
using Laeradr.Simulator.Observability;
using Laeradr.Simulator.Scaled;
using Laeradr.Simulator.Tile;

namespace Hermjoll.Native.Ux.Benchmarks;

internal static class Program
{
    public static int Main()
    {
        IScalingBenchmark[] benchmarks =
        [
            new NativeUxSceneInputBspScalingBenchmark(),
            new NativeUxHvgfH3dcPresentScalingBenchmark(),
            new NativeUxMiniCompilerScalingBenchmark(),
            new NativeUxAtelierQueryAnnotScalingBenchmark(),
        ];

        var results = ScalingBenchmarkRunner.RunAll(benchmarks);
        Console.WriteLine(ScalingBenchmarkRunner.FormatMarkdownTable(results));

        if (!results.All(static r => r.Passed))
        {
            Console.Error.WriteLine("One or more 1x -> 8x native UX/apps scaling benchmarks exceeded their ceiling.");
            return 1;
        }

        return 0;
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Hermjoll.slnx")))
            {
                return dir.FullName;
            }

            dir = dir.Parent;
        }

        throw new InvalidOperationException("Could not locate Hermjoll repository root.");
    }

    private static uint FindTemplate(LaeradrContainer container, string name)
    {
        for (var i = 0; i < container.Templates.Length; i++)
        {
            if (string.Equals(container.Templates[i].Name, name, StringComparison.Ordinal))
            {
                return (uint)i;
            }
        }

        throw new InvalidOperationException($"Benchmark template '{name}' not found.");
    }

    private static int PackTuple(TileEngine tile, ReadOnlySpan<int> slots)
    {
        var current = slots[^1];
        for (var i = slots.Length - 2; i >= 0; i--)
        {
            var con = tile.AllocateCombNode(0);
            tile.LinkPorts(PortValue.FromSlot(con, PortSlot.Aux0), PortValue.FromSlot(slots[i], PortSlot.Principal));
            tile.LinkPorts(PortValue.FromSlot(con, PortSlot.Aux1), PortValue.FromSlot(current, PortSlot.Principal));
            current = con;
        }

        return current;
    }

    /// <summary>
    /// 1. <c>os-native-ux-scene-input-bsp</c>:
    /// Scales native Verdandi 3D Gallery scene graph operations, drag preview + neighbor snap-back,
    /// camera yaw/Y-pan + FOV zoom, ray-cylinder hit-testing, and trusted key routing concurrently across
    /// 4 tiles on the <c>8x8</c> <c>DesktopNative</c> mesh!
    /// </summary>
    private sealed class NativeUxSceneInputBspScalingBenchmark : IScalingBenchmark
    {
        private sealed record BspState(ChipSimulator Sim, uint TemplateIdx, ushort StartTile, ushort TileCount);

        private static readonly Lazy<LaeradrContainer> CompiledContainer = new(() =>
        {
            const string driver = """
                import ux/scene_graph as sg
                import ux/input_router as ir

                func BenchSceneInput
                    rounds : i32
                yields u64
                    var scene = sg.NewGalleryScene()
                    let _ = scene.PlaceCompartment(new_comp_id = 1u64, gallery_id = 0u32, persona_id_val = 1u32, app_kind = 5u8, col = 0, row = 1, title_hash = 1u64)
                    let _ = scene.PlaceCompartment(new_comp_id = 2u64, gallery_id = 0u32, persona_id_val = 1u32, app_kind = 6u8, col = 1, row = 1, title_hash = 2u64)
                    let _ = scene.PlaceCompartment(new_comp_id = 3u64, gallery_id = 0u32, persona_id_val = 1u32, app_kind = 7u8, col = -1, row = 1, title_hash = 3u64)
                    scene.focused_comp_id = 1u64

                    var ok_count : u64 = 0u64
                    var i : i32 = 0
                    while i < rounds do
                        let _ = scene.BeginDrag(target_comp_id = 1u64)
                        let _ = scene.PreviewDrag(dest_col = 1, dest_row = 1)
                        let _ = scene.PreviewDrag(dest_col = 2, dest_row = 1)
                        let _ = scene.CancelDrag()
                        scene.MiddleDragOrbitPan(dx_px = 4.0, dy_px = 1.0)
                        let _ = scene.WheelFovZoom(delta_deg = 0.5)
                        let _ = scene.CenterOnCompartment(target_comp_id = 1u64)
                        let hit = ir.HitTestScreen(scene = borrow! scene, screen_x = 640.0, screen_y = 360.0, vp_w = 1280, vp_h = 720)
                        let kr = ir.RouteKeyEvent(scene = borrow! scene, key_code = ir.KeyAlt(), modifiers = ir.ModAlt())
                        if hit.hit and kr.dispatched then
                            ok_count = ok_count + 1u64
                        end
                        i = i + 1
                    end
                    ret ok_count
                end

                func Main yields u64
                    ret BenchSceneInput(rounds = 1)
                end
                """;
            var linked = NativeUxShellCatalog.CompileAndLinkWithUxShell(
                driver,
                driverNamespace: "ux_scene_bench",
                extraRootTemplates: ["Main", "BenchSceneInput"]);
            return linked.Container!;
        });

        public ScalingBenchmarkSpec Spec { get; } = new(
            Name: "os-native-ux-scene-input-bsp",
            BaseSize: 3,
            WarmupIterations: 6,
            MeasuredIterations: 11);

        public object Prepare(int size)
        {
            var container = CompiledContainer.Value;
            var tplIdx = FindTemplate(container, "BenchSceneInput");
            var cfg = SimulatorConfig.FromProfile(
                ChipProfileKind.DesktopNative,
                maxSteps: 20_000_000,
                enableSpilling: false,
                validateContainer: false);
            var sim = new ChipSimulator(container, cfg);
            return new BspState(sim, tplIdx, StartTile: 16, TileCount: 4);
        }

        public long Run(int size, object? state)
        {
            var s = (BspState)state!;
            for (ushort off = 0; off < s.TileCount; off++)
            {
                var tileId = (ushort)(s.StartTile + off);
                var tile = s.Sim.GetTile(tileId);
                tile.ResetTileGraph();
                var argSlot = tile.AllocateImmU32Node((uint)size);
                tile.LoadTemplateWithRoots(s.TemplateIdx, [PortValue.FromSlot(argSlot, PortSlot.Principal), PortValue.FromRoot(0)]);
            }

            var res = s.Sim.RunParallel(maxSteps: 20_000_000, epochBatchSize: 256);
            if (!res.ReachedNormalForm)
            {
                throw new InvalidOperationException("os-native-ux-scene-input-bsp did not reach normal form.");
            }

            long checksum = (long)res.TotalInteractions;
            for (ushort off = 0; off < s.TileCount; off++)
            {
                var tileId = (ushort)(s.StartTile + off);
                var val = s.Sim.ReadRootValue(0, tileId: tileId);
                if (val.Kind != SimValueKind.U64 || val.AsU64() != (ulong)size)
                {
                    throw new InvalidOperationException($"os-native-ux-scene-input-bsp tile {tileId} mismatch: expected {size}, got {val}.");
                }

                checksum += (long)val.AsU64();
            }

            return checksum;
        }
    }

    /// <summary>
    /// 2. <c>os-native-ux-hvgf-h3dc-present</c>:
    /// Scales native Verdandi <c>NotoSans-Hermjoll.hvgf</c> <c>O(log G)</c> cmap lookup + Unicode shaping
    /// + canonical <c>H3DC</c> v1 command-list composition + live <see cref="DisplayEdgeActor"/>
    /// <c>SubmitCommandList (0x0106)</c> rasterization on <see cref="ChipSimulator"/>!
    /// </summary>
    private sealed class NativeUxHvgfH3dcPresentScalingBenchmark : IScalingBenchmark
    {
        private sealed record H3dcBenchState(
            ChipSimulator Sim,
            PeripheralBus Bus,
            DisplayEdgeActor Display,
            BufferCap CmdBuf,
            BufferCap FbBuf,
            BufferCap FontBuf,
            uint FontLen,
            uint TemplateIdx);

        private static readonly Lazy<byte[]> FontBytes = new(() =>
        {
            var p = Path.Combine(FindRepoRoot(), "os", "ux-shell", "Hermjoll.OS.UxShell", "Assets", "NotoSans-Hermjoll.hvgf");
            return File.ReadAllBytes(p);
        });

        private static readonly Lazy<LaeradrContainer> CompiledContainer = new(() =>
        {
            const string driver = """
                import std/math as math
                import ux/hw_bridge as hw
                import ux/scene_graph as sg
                import ux/input_router as ir
                import ux/hvgf_typography as typo
                import ux/h3dc_compositor as comp

                func BenchHvgfH3dc
                    display_cap : u64
                    cmd_cap : u64
                    cmd_id : u32
                    cmd_gen : u32
                    fb_cap : u64
                    fb_id : u32
                    fb_gen : u32
                    fb_bytes : u32
                    font_cap : u64
                    font_id : u32
                    font_gen : u32
                    font_len : u32
                    rounds : i32
                yields u64
                    let cmd_buf = hw.MakeUxDmaBuf(
                        cap_handle = cmd_cap, buffer_id = cmd_id, generation = cmd_gen,
                        byte_length = 65536u32, permissions = 24u16, owner_actor_id = 0u32)
                    let fb_buf = hw.MakeUxDmaBuf(
                        cap_handle = fb_cap, buffer_id = fb_id, generation = fb_gen,
                        byte_length = fb_bytes, permissions = 24u16, owner_actor_id = 0u32)
                    let f_buf = hw.MakeUxDmaBuf(
                        cap_handle = font_cap, buffer_id = font_id, generation = font_gen,
                        byte_length = ((font_len + 63u32) / 64u32) * 64u32, permissions = 24u16, owner_actor_id = 0u32)

                    let (pst, font) = typo.ParseHvgfContainer(buf = f_buf, base_offset = 0u32, byte_len = font_len)
                    if pst != sg.UxOk() then
                        ret 0u64
                    end

                    var scene = sg.NewGalleryScene()
                    let _ = scene.PlaceCompartment(new_comp_id = 1u64, gallery_id = 0u32, persona_id_val = 1u32, app_kind = 5u8, col = 0, row = 1, title_hash = 1u64)
                    let _ = scene.PlaceCompartment(new_comp_id = 2u64, gallery_id = 0u32, persona_id_val = 1u32, app_kind = 6u8, col = 1, row = 1, title_hash = 2u64)
                    scene.focused_comp_id = 1u64
                    let a11y = ir.MakeAccessibilitySettings(high_contrast = false, reduced_motion = false, text_scale = 1.0)
                    let jd = math.JulianDateFromGregorianUtc(year = 2026i64, month = 12, day = 12, hour = 17, minute = 30, second = 0, nanosecond = 0i64)

                    var ip_cps : Array[64, u32] = mut [0u32; 64]
                    ip_cps[0] = 49u32
                    ip_cps[1] = 50u32
                    ip_cps[2] = 55u32
                    ip_cps[3] = 46u32
                    ip_cps[4] = 48u32
                    ip_cps[5] = 46u32
                    ip_cps[6] = 48u32
                    ip_cps[7] = 46u32
                    ip_cps[8] = 49u32

                    var ok_frames : u64 = 0u64
                    var i : i32 = 0
                    while i < rounds do
                        let run = typo.ShapeCodepoints(buf = f_buf, font = font, cps = ip_cps, cp_count = 9, max_width_fu = 0)
                        let fr = comp.ComposeAndPresentFrame(
                            display_cap = display_cap,
                            scene = scene,
                            a11y = a11y,
                            jd = jd,
                            cmd_buf = cmd_buf,
                            fb_buf = fb_buf,
                            font_buf = f_buf,
                            font = font,
                            use_hvgf_font = false,
                            vp_w = 320,
                            vp_h = 180)
                        if fr.ok and (run.glyph_count == 9) then
                            ok_frames = ok_frames + 1u64
                        end
                        i = i + 1
                    end
                    ret ok_frames
                end

                func Main yields u64
                    ret 0u64
                end
                """;
            var linked = NativeUxShellCatalog.CompileAndLinkWithUxShell(
                driver,
                driverNamespace: "ux_h3dc_bench",
                extraRootTemplates: ["Main", "BenchHvgfH3dc"]);
            return linked.Container!;
        });

        public ScalingBenchmarkSpec Spec { get; } = new(
            Name: "os-native-ux-hvgf-h3dc-present",
            BaseSize: 1,
            WarmupIterations: 4,
            MeasuredIterations: 9);

        public object Prepare(int size)
        {
            var container = CompiledContainer.Value;
            var tplIdx = FindTemplate(container, "BenchHvgfH3dc");
            var cfg = SimulatorConfig.FromProfile(
                ChipProfileKind.DesktopNative,
                maxSteps: 30_000_000,
                enableSpilling: false,
                validateContainer: false);
            var sim = new ChipSimulator(container, cfg);
            var bus = new PeripheralBus(sim, enableReplayRecording: false);
            var display = new DisplayEdgeActor(
                bus.Directory.AllocatePeripheralActorId(),
                bus.Buffers,
                sim.ClockActor,
                features: DisplayFeatures.CommandList | DisplayFeatures.DirtyRect | DisplayFeatures.Mailbox | DisplayFeatures.DynamicResize | DisplayFeatures.HotplugConnector);
            var dispDesc = bus.AttachPeripheral(display);
            _ = bus.Send(bus.RootDirectoryCap, PeripheralCommandIds.ClaimDevice, dispDesc.DeviceId);
            display.SetDynamicViewportSize(320, 180);

            var fontBytes = FontBytes.Value;
            var fbSize = (ulong)display.ActiveMode.StrideBytes * display.ActiveMode.Height;
            if (!bus.Buffers.TryAllocate(0, 65536, CapPermissions.Read | CapPermissions.Write, 8 * 1024 * 1024, out var cmdCap, out _)
                || !bus.Buffers.TryAllocate(0, fbSize, CapPermissions.Read | CapPermissions.Write, 8 * 1024 * 1024, out var fbCap, out _)
                || !bus.Buffers.TryAllocate(0, (ulong)fontBytes.Length, CapPermissions.Read | CapPermissions.Write, 8 * 1024 * 1024, out var fontCap, out _))
            {
                throw new InvalidOperationException("Failed to allocate DMA buffers for H3DC benchmark.");
            }

            bus.Buffers.TryWriteComputeBytes(fontCap, 0, fontBytes, out _);
            return new H3dcBenchState(sim, bus, display, cmdCap, fbCap, fontCap, (uint)fontBytes.Length, tplIdx);
        }

        public long Run(int size, object? state)
        {
            var s = (H3dcBenchState)state!;
            var tile0 = s.Sim.GetTile(0);
            tile0.ResetTileGraph();
            var args = PackTuple(tile0, [
                s.Sim.CreateBootCapability(0, s.Display.ActorId, CapPermissions.All),
                s.Sim.CreateBufferCapability(0, s.CmdBuf.BufferId, s.CmdBuf.Generation, CapPermissions.Read | CapPermissions.Write),
                tile0.AllocateImmU32Node(s.CmdBuf.BufferId),
                tile0.AllocateImmU32Node(s.CmdBuf.Generation),
                s.Sim.CreateBufferCapability(0, s.FbBuf.BufferId, s.FbBuf.Generation, CapPermissions.Read | CapPermissions.Write),
                tile0.AllocateImmU32Node(s.FbBuf.BufferId),
                tile0.AllocateImmU32Node(s.FbBuf.Generation),
                tile0.AllocateImmU32Node((uint)s.FbBuf.ByteLength),
                s.Sim.CreateBufferCapability(0, s.FontBuf.BufferId, s.FontBuf.Generation, CapPermissions.Read | CapPermissions.Write),
                tile0.AllocateImmU32Node(s.FontBuf.BufferId),
                tile0.AllocateImmU32Node(s.FontBuf.Generation),
                tile0.AllocateImmU32Node(s.FontLen),
                tile0.AllocateImmU32Node((uint)size),
            ]);
            tile0.LoadTemplateWithRoots(s.TemplateIdx, [PortValue.FromSlot(args, PortSlot.Principal), PortValue.FromRoot(0)]);

            var res = s.Sim.RunParallel(maxSteps: 30_000_000, epochBatchSize: 256);
            if (!res.ReachedNormalForm)
            {
                throw new InvalidOperationException("os-native-ux-hvgf-h3dc-present did not reach normal form.");
            }

            var val = s.Sim.ReadRootValue(0);
            if (val.Kind != SimValueKind.U64 || val.AsU64() != (ulong)size)
            {
                throw new InvalidOperationException($"os-native-ux-hvgf-h3dc-present mismatch: expected {size}, got {val}.");
            }

            return (long)val.AsU64() + (long)res.TotalInteractions;
        }
    }

    /// <summary>
    /// 3. <c>os-native-ux-mini-compiler</c>:
    /// Scales the native Verdandi-in-Verdandi <c>VerdandiMiniCompiler</c> (lex + parse + linear net emit
    /// + pure Verdandi SHA-256 + on-chip unprivileged <c>.lbc</c> validator) directly on <see cref="ChipSimulator"/>!
    /// </summary>
    private sealed class NativeUxMiniCompilerScalingBenchmark : IScalingBenchmark
    {
        private sealed record CompBenchState(
            ChipSimulator Sim,
            PeripheralBus Bus,
            BufferCap SrcBuf,
            BufferCap OutBuf,
            uint SrcLen,
            uint TemplateIdx);

        private static readonly byte[] SourceBytes = Encoding.UTF8.GetBytes("func Main yields i32 let a = 6 * 7 ret a + 58 end");

        private static readonly Lazy<LaeradrContainer> CompiledContainer = new(() =>
        {
            const string driver = """
                import ux/hw_bridge as hw
                import apps/verdandi_mini_compiler as mc

                func BenchMiniCompiler
                    src_cap : u64
                    src_id : u32
                    src_gen : u32
                    src_len : u32
                    out_cap : u64
                    out_id : u32
                    out_gen : u32
                    rounds : i32
                yields u64
                    let sbuf = hw.MakeUxDmaBuf(
                        cap_handle = src_cap, buffer_id = src_id, generation = src_gen,
                        byte_length = 4096u32, permissions = 24u16, owner_actor_id = 0u32)
                    let obuf = hw.MakeUxDmaBuf(
                        cap_handle = out_cap, buffer_id = out_id, generation = out_gen,
                        byte_length = 8192u32, permissions = 24u16, owner_actor_id = 0u32)

                    var ok_count : u64 = 0u64
                    var i : i32 = 0
                    while i < rounds do
                        let res = mc.CompileVerdandiToLbc(
                            src_buf = sbuf, src_offset = 0u32, src_len = src_len,
                            out_buf = obuf, out_offset = 0u32, out_cap = 8192u32)
                        if (res.status == mc.CompOk()) and (res.lbc_byte_len >= 64u32) then
                            ok_count = ok_count + 1u64
                        end
                        i = i + 1
                    end
                    ret ok_count
                end

                func Main yields u64
                    ret 0u64
                end
                """;
            var linked = NativeAppsCatalog.CompileAndLinkWithApps(
                driver,
                driverNamespace: "mini_comp_bench",
                extraRootTemplates: ["Main", "BenchMiniCompiler"]);
            return linked.Container!;
        });

        public ScalingBenchmarkSpec Spec { get; } = new(
            Name: "os-native-ux-mini-compiler",
            BaseSize: 1,
            WarmupIterations: 4,
            MeasuredIterations: 9);

        public object Prepare(int size)
        {
            var container = CompiledContainer.Value;
            var tplIdx = FindTemplate(container, "BenchMiniCompiler");
            var cfg = SimulatorConfig.FromProfile(
                ChipProfileKind.DesktopNative,
                maxSteps: 30_000_000,
                enableSpilling: false,
                validateContainer: false);
            var sim = new ChipSimulator(container, cfg);
            var bus = new PeripheralBus(sim, enableReplayRecording: false);
            if (!bus.Buffers.TryAllocate(0, 4096, CapPermissions.Read | CapPermissions.Write, 65536, out var srcCap, out _)
                || !bus.Buffers.TryAllocate(0, 8192, CapPermissions.Read | CapPermissions.Write, 65536, out var outCap, out _))
            {
                throw new InvalidOperationException("Failed to allocate DMA buffers for mini-compiler benchmark.");
            }

            bus.Buffers.TryWriteComputeBytes(srcCap, 0, SourceBytes, out _);
            return new CompBenchState(sim, bus, srcCap, outCap, (uint)SourceBytes.Length, tplIdx);
        }

        public long Run(int size, object? state)
        {
            var s = (CompBenchState)state!;
            var tile0 = s.Sim.GetTile(0);
            tile0.ResetTileGraph();
            var args = PackTuple(tile0, [
                s.Sim.CreateBufferCapability(0, s.SrcBuf.BufferId, s.SrcBuf.Generation, CapPermissions.Read | CapPermissions.Write),
                tile0.AllocateImmU32Node(s.SrcBuf.BufferId),
                tile0.AllocateImmU32Node(s.SrcBuf.Generation),
                tile0.AllocateImmU32Node(s.SrcLen),
                s.Sim.CreateBufferCapability(0, s.OutBuf.BufferId, s.OutBuf.Generation, CapPermissions.Read | CapPermissions.Write),
                tile0.AllocateImmU32Node(s.OutBuf.BufferId),
                tile0.AllocateImmU32Node(s.OutBuf.Generation),
                tile0.AllocateImmU32Node((uint)size),
            ]);
            tile0.LoadTemplateWithRoots(s.TemplateIdx, [PortValue.FromSlot(args, PortSlot.Principal), PortValue.FromRoot(0)]);

            var res = s.Sim.RunParallel(maxSteps: 30_000_000, epochBatchSize: 256);
            if (!res.ReachedNormalForm)
            {
                throw new InvalidOperationException("os-native-ux-mini-compiler did not reach normal form.");
            }

            var val = s.Sim.ReadRootValue(0);
            if (val.Kind != SimValueKind.U64 || val.AsU64() != (ulong)size)
            {
                throw new InvalidOperationException($"os-native-ux-mini-compiler mismatch: expected {size}, got {val}.");
            }

            return (long)val.AsU64() + (long)res.TotalInteractions;
        }
    }

    /// <summary>
    /// 4. <c>os-native-ux-atelier-query-annot</c>:
    /// Scales the native Option C Initial Gallery &amp; Universal Annotations hot paths
    /// (<c>SeedInitialAtelierGallery</c> + <c>row_span: 1..2</c> projection + <c>BuildDirectoryViewRows</c>
    /// + <c>BuildContactsViewRows</c> + <c>BuildVisibleMessagesView</c> + <c>CountAnnotationsForAnchor</c>
    /// across all 4 anchor classes + canonical <c>"HANT"</c> v1 serialize/deserialize round-trip)
    /// directly on <c>8x8</c> BSP <see cref="ChipSimulator"/>!
    /// </summary>
    private sealed class NativeUxAtelierQueryAnnotScalingBenchmark : IScalingBenchmark
    {
        private sealed record AtelierBenchState(
            ChipSimulator Sim,
            PeripheralBus Bus,
            BufferCap RamBuf,
            BufferCap HantBuf,
            uint TemplateIdx);

        private static readonly Lazy<LaeradrContainer> CompiledContainer = new(() =>
        {
            const string driver = """
                import ux/hw_bridge as hw
                import ux/scene_graph as sg
                import ux/input_router as ir
                import apps/system_directory as sysdir
                import apps/docs_contacts_annotations as dca

                func SeedAnnot
                    ram : hw.UxDmaBuf
                    slot_idx : u32
                    akind : u8
                    aid : u64
                yields u64
                    let aoff = ir.RamAnnotStoreOff() + (slot_idx * ir.AnnotStride())
                    var w : u64 = ram.StoreU8(offset = aoff + 0u32, value = 1u8)
                    w = w.BitOr(other = ram.StoreU8(offset = aoff + 1u32, value = 0u8))
                    w = w.BitOr(other = ram.StoreU8(offset = aoff + 2u32, value = akind))
                    w = w.BitOr(other = ram.StoreU8(offset = aoff + 3u32, value = 0u8))
                    w = w.BitOr(other = ram.StoreU32(offset = aoff + 4u32, value = 8u32))
                    w = w.BitOr(other = ram.StoreU64(offset = aoff + 8u32, value = aid))
                    w = w.BitOr(other = ram.StoreU32(offset = aoff + 16u32, value = 4u32))
                    w = w.BitOr(other = ram.StoreU32(offset = aoff + 20u32, value = 0x65746F4Eu32))
                    w = w.BitOr(other = ram.StoreU64(offset = aoff + 32u32, value = 0x3165746F4E766950u64))
                    ret w
                end

                func BenchAtelierQueryAnnot
                    ram_cap : u64
                    ram_id : u32
                    ram_gen : u32
                    hant_cap : u64
                    hant_id : u32
                    hant_gen : u32
                    rounds : i32
                yields u64
                    let ram = hw.MakeUxDmaBuf(
                        cap_handle = ram_cap, buffer_id = ram_id, generation = ram_gen,
                        byte_length = 40960u32, permissions = 24u16, owner_actor_id = 0u32)
                    let hant_buf = hw.MakeUxDmaBuf(
                        cap_handle = hant_cap, buffer_id = hant_id, generation = hant_gen,
                        byte_length = 4096u32, permissions = 24u16, owner_actor_id = 0u32)

                    var init_sc = sg.NewAtelierGalleryScene()
                    let init_s = sg.SeedInitialAtelierGallery(scene = borrow! init_sc, gallery_id = 0u32, owner_persona_id = 1u32)
                    if init_s != sg.UxOk() then
                        ret 0u64
                    end

                    // Seed 2 local personas into RamLocalRosterOff (10240) with strict SWI causal barrier after FillZero!
                    let z_ros = ram.FillZero(offset = 10240u32, length = 640u32)
                    if z_ros != 0u64 then
                        ret 1001u64
                    end
                    var ws : u64 = ram.StoreU32(offset = 10240u32 + 0u32, value = 1u32)
                    ws = ws.BitOr(other = ram.StoreU32(offset = 10240u32 + 8u32, value = 6u32))
                    ws = ws.BitOr(other = ram.StoreU32(offset = 10240u32 + 12u32, value = 15u32))
                    ws = ws.BitOr(other = ram.StoreU64(offset = 10240u32 + 136u32, value = 0x00006E6F64726F47u64))
                    ws = ws.BitOr(other = ram.StoreU64(offset = 10240u32 + 168u32, value = 0x702E6E6F64726F67u64))
                    ws = ws.BitOr(other = ram.StoreU64(offset = 10240u32 + 176u32, value = 0x006C616E6F737265u64))
                    ws = ws.BitOr(other = ram.StoreU32(offset = 10560u32 + 0u32, value = 1u32))
                    ws = ws.BitOr(other = ram.StoreU32(offset = 10560u32 + 8u32, value = 8u32))
                    ws = ws.BitOr(other = ram.StoreU32(offset = 10560u32 + 12u32, value = 17u32))
                    ws = ws.BitOr(other = ram.StoreU64(offset = 10560u32 + 136u32, value = 0x6863726165736552u64))
                    ws = ws.BitOr(other = ram.StoreU64(offset = 10560u32 + 168u32, value = 0x6863726165736572u64))
                    ws = ws.BitOr(other = ram.StoreU64(offset = 10560u32 + 176u32, value = 0x6E6F737265702E68u64))
                    ws = ws.BitOr(other = ram.StoreU8(offset = 10560u32 + 184u32, value = 97u8))
                    if ws != 0u64 then
                        ret 1002u64
                    end

                    let wi = sysdir.InitUnlockedAtelierSessionState(ram = ram, scene = borrow! init_sc, active_slot = 0u32, nic_hw_addr = 0x0248_4A00_0000_0001u64)
                    if wi != 0u64 then
                        ret 1003u64
                    end

                    // Seed 4 private annotations (one per target class: Directory, Documentation, Contact, Message)
                    var wa : u64 = SeedAnnot(ram = ram, slot_idx = 0u32, akind = ir.AnnotKindDirDomain(), aid = 200u64)
                    wa = wa.BitOr(other = SeedAnnot(ram = ram, slot_idx = 1u32, akind = ir.AnnotKindDocPara(), aid = 0u64))
                    wa = wa.BitOr(other = SeedAnnot(ram = ram, slot_idx = 2u32, akind = ir.AnnotKindContact(), aid = 1u64))
                    wa = wa.BitOr(other = SeedAnnot(ram = ram, slot_idx = 3u32, akind = ir.AnnotKindMessage(), aid = 1u64))
                    wa = wa.BitOr(other = hant_buf.FillZero(offset = 0u32, length = 4096u32))
                    if wa != 0u64 then
                        ret 1004u64
                    end

                    var ok_count : u64 = 0u64
                    var i : i32 = 0
                    while i < rounds do
                        var sc = sg.NewAtelierGalleryScene()
                        let _ = sc.SetPersonaFilter(pid = 1u32, visible = true, audio_muted = false)
                        let st = sg.SeedInitialAtelierGallery(scene = borrow! sc, gallery_id = 0u32, owner_persona_id = 1u32)
                        let p0 = sc.ProjectSlot(slot_index = 0, vp_w = 1920, vp_h = 1080)
                        let p1 = sc.ProjectSlot(slot_index = 1, vp_w = 1920, vp_h = 1080)
                        let p2 = sc.ProjectSlot(slot_index = 2, vp_w = 1920, vp_h = 1080)
                        let p3 = sc.ProjectSlot(slot_index = 3, vp_w = 1920, vp_h = 1080)

                        let d_pers = ir.BuildDirectoryViewRows(
                            ram = ram, tab = ir.DirTabPersonas(), scope = ir.DirScopeAll(),
                            sort_col = 0u32, sort_desc = false, search_off = ir.RamDirSearchOff(), search_len = 0u32)
                        let d_doms = ir.BuildDirectoryViewRows(
                            ram = ram, tab = ir.DirTabDomains(), scope = ir.DirScopeAll(),
                            sort_col = 0u32, sort_desc = false, search_off = ir.RamDirSearchOff(), search_len = 0u32)

                        let vis = ir.ActiveVisiblePersonaMask(ram = ram)
                        let cview = ir.BuildContactsViewRows(ram = ram, vis_persona_mask = vis, filter_contact_id = 0u32)
                        let mview = ir.BuildVisibleMessagesView(ram = ram, visible_contact_mask = cview.checked_visible_contact_mask, vis_persona_mask = vis)

                        // Exercise R8-14 checked-contact bitmask filtering + tri-state toggle + restore.
                        var cb_ok : bool = false
                        if ((cview.count == 3u32) and (cview.checked_visible_count == 3u32)) and (mview.count == 4u32) then
                            let wt1 = dca.ToggleContactChecked(ram = ram, cid = 1u32)
                            if wt1 == 0u64 then
                                let cv_part = ir.BuildContactsViewRows(ram = ram, vis_persona_mask = vis, filter_contact_id = 0u32)
                                let mv_part = ir.BuildVisibleMessagesView(ram = ram, visible_contact_mask = cv_part.checked_visible_contact_mask, vis_persona_mask = vis)
                                let hdr_part = ir.ContactsHeaderCheckboxState(visible_count = cv_part.count, checked_visible_count = cv_part.checked_visible_count)
                                if ((hdr_part == ir.CheckboxStateIndeterminate()) and (cv_part.checked_visible_count == 2u32)) and (mv_part.count == 2u32) then
                                    let wt2 = dca.ToggleAllVisibleContactsChecked(ram = ram, vis_mask = vis, filter_contact_id = 0u32)
                                    if wt2 == 0u64 then
                                        let cv_all = ir.BuildContactsViewRows(ram = ram, vis_persona_mask = vis, filter_contact_id = 0u32)
                                        let mv_all = ir.BuildVisibleMessagesView(ram = ram, visible_contact_mask = cv_all.checked_visible_contact_mask, vis_persona_mask = vis)
                                        if (cv_all.checked_visible_count == 3u32) and (mv_all.count == 4u32) then
                                            // Exercise R8-15 derived subject preview + wrapped body layout + simultaneous multi-open toggle
                                            // with strict SWI causal barriers between each RAM read phase and write phase!
                                            let (bo0, bl0) = ir.GetMessageBodySlice(ram = ram, mslot = 0u32)
                                            let (sub_c, sub_dots) = ir.ComputeDerivedSubjectLen(ram = ram, body_off = bo0, body_len = bl0)
                                            let rh0 = ir.ComputeMessageRowHeight(ram = ram, mslot = 0u32, is_child = false)
                                            let rh1_c = ir.ComputeMessageRowHeight(ram = ram, mslot = 1u32, is_child = true)
                                            if ((sub_c > 0u32) and sub_dots) and ((rh0 == 46) and (rh1_c == 25)) then
                                                let wt_m1 = ram.StoreU32(offset = (ir.RamMessagesOff() + (1u32 * ir.MessageStride())) + 20u32, value = 0u32)
                                                let wt_m2 = ram.StoreU32(offset = (ir.RamMessagesOff() + (2u32 * ir.MessageStride())) + 20u32, value = 0u32)
                                                if (wt_m1.BitOr(other = wt_m2)) == 0u64 then
                                                    let rh1_e = ir.ComputeMessageRowHeight(ram = ram, mslot = 1u32, is_child = true)
                                                    let rh2_e = ir.ComputeMessageRowHeight(ram = ram, mslot = 2u32, is_child = false)
                                                    let (hk_n, hi_n) = ir.HitTestContactsSurfaceV2(
                                                        ram = ram, local_u = 354.0 / 390.0, local_v = 353.0 / 520.0,
                                                        search_len = 0u32, visible_contacts = cv_all.count, mview = mv_all,
                                                        offline_prompt_active = 0u32, tag_edit_active = false,
                                                        is_unintroduced_view = false, has_mutual_option = false,
                                                        compose_modal_open = 0u32, compose_modal_slide_step = 0u32)
                                                    if ((rh1_e == 57) and (rh2_e == 57)) and ((hk_n == ir.CntHitMsgNote()) and (hi_n == 2u32)) then
                                                        let wr_m1 = ram.StoreU32(offset = (ir.RamMessagesOff() + (1u32 * ir.MessageStride())) + 20u32, value = 1u32)
                                                        let wr_m2 = ram.StoreU32(offset = (ir.RamMessagesOff() + (2u32 * ir.MessageStride())) + 20u32, value = 1u32)
                                                        if (wr_m1.BitOr(other = wr_m2)) == 0u64 then
                                                            cb_ok = true
                                                        end
                                                    end
                                                end
                                            end
                                        end
                                    end
                                end
                            end
                        end

                        let a0 = ir.CountAnnotationsForAnchor(ram = ram, owner_slot_mask = vis, anchor_kind = ir.AnnotKindDirDomain(), anchor_id = 200u64)
                        let a1 = ir.CountAnnotationsForAnchor(ram = ram, owner_slot_mask = vis, anchor_kind = ir.AnnotKindDocPara(), anchor_id = 0u64)
                        let a2 = ir.CountAnnotationsForAnchor(ram = ram, owner_slot_mask = vis, anchor_kind = ir.AnnotKindContact(), anchor_id = 1u64)
                        let a3 = ir.CountAnnotationsForAnchor(ram = ram, owner_slot_mask = vis, anchor_kind = ir.AnnotKindMessage(), anchor_id = 1u64)

                        let layout_ok = ((st == sg.UxOk()) and (p0.visible and p1.visible)) and (p2.visible and p3.visible)
                        let query_ok = (((d_pers.count == 2u32) and (d_doms.count >= 3u32)) and ((cview.count == 3u32) and (mview.count == 4u32))) and cb_ok
                        let a_sum = (a0 + a1) + (a2 + a3)

                        // Strict SWI causal barrier forcing ALL read-only RAM queries & toggle restores to settle
                        // BEFORE Serialize/DeserializePersonaHantPlaintext execute!
                        var des_w : u64 = 1u64
                        if query_ok and (a_sum == 4u32) then
                            let (ser_w, pt_len) = dca.SerializePersonaHantPlaintext(
                                ram = ram, owner_slot = 0u32, dst_buf = hant_buf, dst_off = 0u32, max_len = 3900u32)
                            if (ser_w == 0u64) and (pt_len >= 16u32) then
                                des_w = dca.DeserializePersonaHantPlaintext(
                                    ram = ram, owner_slot = 0u32, src_buf = hant_buf, src_off = 0u32, pt_len = pt_len)
                            end
                        end

                        if layout_ok and (des_w == 0u64) then
                            ok_count = ok_count + 1u64
                        end

                        // Strict per-iteration SWI causal barrier so Tile 0 executes linearly with zero graph duplication!
                        if ok_count == 0u64 then
                            i = i + 1
                        else
                            i = i + 1
                        end
                    end
                    ret ok_count
                end

                func Main yields u64
                    ret 0u64
                end
                """;
            var linked = NativeAppsCatalog.CompileAndLinkWithApps(
                driver,
                driverNamespace: "atelier_query_annot_bench",
                extraRootTemplates: ["Main", "BenchAtelierQueryAnnot"]);
            return linked.Container!;
        });

        public ScalingBenchmarkSpec Spec { get; } = new(
            Name: "os-native-ux-atelier-query-annot",
            BaseSize: 2,
            WarmupIterations: 4,
            MeasuredIterations: 9);

        public object Prepare(int size)
        {
            var container = CompiledContainer.Value;
            var tplIdx = FindTemplate(container, "BenchAtelierQueryAnnot");
            var cfg = SimulatorConfig.FromProfile(
                ChipProfileKind.DesktopNative,
                maxSteps: 50_000_000,
                enableSpilling: false,
                validateContainer: false);
            var sim = new ChipSimulator(container, cfg);
            var bus = new PeripheralBus(sim, enableReplayRecording: false);
            if (!bus.Buffers.TryAllocate(0, 40960, CapPermissions.Read | CapPermissions.Write, 128 * 1024, out var ramCap, out _)
                || !bus.Buffers.TryAllocate(0, 4096, CapPermissions.Read | CapPermissions.Write, 128 * 1024, out var hantCap, out _))
            {
                throw new InvalidOperationException("Failed to allocate DMA buffers for Atelier query/annotations benchmark.");
            }

            return new AtelierBenchState(sim, bus, ramCap, hantCap, tplIdx);
        }

        public long Run(int size, object? state)
        {
            var s = (AtelierBenchState)state!;
            var tile0 = s.Sim.GetTile(0);
            tile0.ResetTileGraph();
            var args = PackTuple(tile0, [
                s.Sim.CreateBufferCapability(0, s.RamBuf.BufferId, s.RamBuf.Generation, CapPermissions.Read | CapPermissions.Write),
                tile0.AllocateImmU32Node(s.RamBuf.BufferId),
                tile0.AllocateImmU32Node(s.RamBuf.Generation),
                s.Sim.CreateBufferCapability(0, s.HantBuf.BufferId, s.HantBuf.Generation, CapPermissions.Read | CapPermissions.Write),
                tile0.AllocateImmU32Node(s.HantBuf.BufferId),
                tile0.AllocateImmU32Node(s.HantBuf.Generation),
                tile0.AllocateImmU32Node((uint)size),
            ]);
            tile0.LoadTemplateWithRoots(s.TemplateIdx, [PortValue.FromSlot(args, PortSlot.Principal), PortValue.FromRoot(0)]);

            var res = s.Sim.RunParallel(maxSteps: 50_000_000, epochBatchSize: 256);
            if (!res.ReachedNormalForm)
            {
                throw new InvalidOperationException("os-native-ux-atelier-query-annot did not reach normal form.");
            }

            var val = s.Sim.ReadRootValue(0);
            if (val.Kind != SimValueKind.U64 || val.AsU64() != (ulong)size)
            {
                throw new InvalidOperationException($"os-native-ux-atelier-query-annot mismatch: expected {size}, got {val}.");
            }

            return (long)val.AsU64() + (long)res.TotalInteractions;
        }
    }
}
