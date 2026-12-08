using Avalonia.Input;
using Laeradr.Peripherals.Bus;
using Laeradr.Peripherals.Input;
using Laeradr.Workbench;
using Xunit;

namespace Laeradr.Peripherals.Tests;

public sealed class WorkbenchViewModelTests
{
    [Fact]
    public void WorkbenchViewModel_Initializes_RendersFrames_And_ResizesDisplay()
    {
        using var vm = new WorkbenchViewModel();

        Assert.Equal(1280U, vm.DisplayWidth);
        Assert.Equal(720U, vm.DisplayHeight);
        Assert.Equal(1UL, vm.PresentedFrames);
        Assert.Equal(64, vm.FramebufferSha256.Length);
        Assert.Equal(16, vm.TileHeatmap.Count);
        Assert.True(vm.Devices.Count >= 7); // Clock + Display + Keyboard + Pointer + IMU + 2 NICs

        var firstHash = vm.FramebufferSha256;
        vm.RenderDemoFrame(useDirtyRect: true);
        Assert.Equal(2UL, vm.PresentedFrames);
        Assert.Equal(1UL, vm.DirtyRectUpdates);
        Assert.NotEqual(firstHash, vm.FramebufferSha256);

        Assert.True(vm.ResizeDisplay(640, 360));
        Assert.Equal(640U, vm.DisplayWidth);
        Assert.Equal(360U, vm.DisplayHeight);
        Assert.False(vm.ResizeDisplay(16, 16));
    }

    [Fact]
    public void WorkbenchViewModel_BridgesKeyboard_Pointer_FocusLoss_And_Virtual6AxisImuPresets()
    {
        using var vm = new WorkbenchViewModel();

        // Keyboard + focus-loss release guard
        vm.OnKeyEvent(0x04, KeyAction.Down, Laeradr.Peripherals.Input.KeyModifiers.LShift, utf8Codepoint: 'A');
        Assert.Equal(1UL, vm.CapturedKeyCount);
        vm.OnWindowFocusLost();
        Assert.Equal(2UL, vm.CapturedKeyCount); // synthetic Up emitted!
        vm.OnWindowFocusGained();

        // Pointer absolute -> relative toggle -> wheel -> release capture
        vm.OnPointerMoved(320, 180, 1280, 720);
        vm.OnPointerButton(0, isDown: true);
        vm.OnPointerWheel(0, 1.0);
        Assert.True(vm.CapturedPointerEventCount >= 3);

        vm.IsRelativePointerMode = true;
        Assert.True(vm.IsRelativePointerMode);
        Assert.Equal(PointerMode.Relative, vm.PointerDevice.ActiveMode);
        vm.OnPointerMoved(100, 100, 1280, 720);
        vm.OnPointerMoved(115, 90, 1280, 720);
        vm.ReleaseRelativePointerCapture();
        Assert.False(vm.IsRelativePointerMode);

        // 6-Axis Virtual IMU presets and gravity norm verification
        vm.ApplyImuFlatPreset();
        Assert.Equal(0f, vm.ImuAccelX, precision: 3);
        Assert.Equal(0f, vm.ImuAccelY, precision: 3);
        Assert.Equal(ImuEdgeActor.StandardGravityMps2, vm.ImuAccelZ, precision: 3);

        vm.ApplyImuPortraitPreset();
        Assert.Equal(0f, vm.ImuAccelX, precision: 3);
        Assert.Equal(ImuEdgeActor.StandardGravityMps2, vm.ImuAccelY, precision: 3);
        Assert.Equal(0f, vm.ImuAccelZ, precision: 3);

        vm.ApplyImuLandscapePreset();
        Assert.Equal(ImuEdgeActor.StandardGravityMps2, vm.ImuAccelX, precision: 3);
        Assert.Equal(0f, vm.ImuAccelY, precision: 3);
        Assert.Equal(0f, vm.ImuAccelZ, precision: 3);

        vm.ImuPitchDegrees = 35;
        vm.ImuRollDegrees = -25;
        vm.ImuYawDegrees = 45;
        vm.ImuGyroX = 1.5;
        vm.ImuGyroY = -0.5;
        vm.ImuGyroZ = 0.25;
        var norm = MathF.Sqrt((vm.ImuAccelX * vm.ImuAccelX) + (vm.ImuAccelY * vm.ImuAccelY) + (vm.ImuAccelZ * vm.ImuAccelZ));
        Assert.Equal(ImuEdgeActor.StandardGravityMps2, norm, precision: 3);

        var prevSamples = vm.ImuSampleCount;
        vm.TriggerImuShakeImpulse();
        Assert.Equal(prevSamples + 1, vm.ImuSampleCount);
        Assert.Contains("Accel", vm.ImuReadout, StringComparison.Ordinal);
    }

    [Fact]
    public void WorkbenchViewModel_HotPlug_TileStepping_NicFlipFrame_Partition_And_HidKeyMapper()
    {
        using var vm = new WorkbenchViewModel();

        // Tile stepping advances simulation and records real tile interactions
        vm.StepSimulation(32);
        Assert.Equal(32UL, vm.GlobalStep);
        Assert.True(vm.TotalInteractions > 0);
        Assert.Contains("ops", vm.TileHeatmap[0].Label, StringComparison.Ordinal);

        // Hot-plug attach & detach
        var extraImu = vm.AttachExtraImu();
        var extraKbd = vm.AttachExtraKeyboard();
        Assert.Contains(vm.Devices, d => d.DeviceId == extraImu.DeviceId && d.State == DeviceState.Unclaimed);
        Assert.Contains(vm.Devices, d => d.DeviceId == extraKbd.DeviceId && d.State == DeviceState.Unclaimed);
        Assert.True(vm.DetachDevice(extraImu.DeviceId));
        Assert.Contains(vm.Devices, d => d.DeviceId == extraImu.DeviceId && d.State == DeviceState.Detached);

        // NIC FLIP frame over VirtualSwitch + partition toggle + UDP toggle
        Assert.True(vm.SendTestFlipFrame());
        Assert.Equal(1UL, vm.NicTxFrames);
        Assert.Equal(1UL, vm.NicRxFrames);

        vm.ToggleSwitchPartition();
        Assert.True(vm.IsSwitchPartitioned);
        vm.SendTestFlipFrame();
        Assert.Equal(1UL, vm.NicRxFrames); // blocked while partitioned!
        Assert.True(vm.NicDroppedFrames >= 1);

        vm.ToggleSwitchPartition();
        Assert.False(vm.IsSwitchPartitioned);
        vm.ToggleNicBackendMode();
        Assert.Contains("UdpEncap", vm.NicBackendMode, StringComparison.Ordinal);
        Assert.True(vm.SendTestFlipFrame());
        vm.ToggleNicBackendMode();
        Assert.Contains("VirtualSwitch", vm.NicBackendMode, StringComparison.Ordinal);

        // HidKeyMapper coverage
        Assert.Equal((ushort)0x04, HidKeyMapper.MapKeyToHidUsage(Key.A));
        Assert.Equal((ushort)0x1E, HidKeyMapper.MapKeyToHidUsage(Key.D1));
        Assert.Equal((ushort)0x28, HidKeyMapper.MapKeyToHidUsage(Key.Enter));
        Assert.Equal((ushort)0x29, HidKeyMapper.MapKeyToHidUsage(Key.Escape));
        Assert.Equal((ushort)0x2C, HidKeyMapper.MapKeyToHidUsage(Key.Space));
        Assert.Equal((ushort)0x00, HidKeyMapper.MapKeyToHidUsage(Key.None));
        var mods = HidKeyMapper.MapModifiers(
            Avalonia.Input.KeyModifiers.Shift
            | Avalonia.Input.KeyModifiers.Control
            | Avalonia.Input.KeyModifiers.Alt
            | Avalonia.Input.KeyModifiers.Meta);
        Assert.True(mods.HasFlag(Laeradr.Peripherals.Input.KeyModifiers.LShift));
        Assert.True(mods.HasFlag(Laeradr.Peripherals.Input.KeyModifiers.LCtrl));
        Assert.True(mods.HasFlag(Laeradr.Peripherals.Input.KeyModifiers.LAlt));
        Assert.True(mods.HasFlag(Laeradr.Peripherals.Input.KeyModifiers.LMeta));
    }
}
