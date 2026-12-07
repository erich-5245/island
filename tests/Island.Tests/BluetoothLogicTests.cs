using Island.Modules.Bluetooth;

namespace Island.Tests;

public class BluetoothLogicTests
{
    [Theory]
    [InlineData((byte)80, 80)]
    [InlineData(55, 55)]
    [InlineData((uint)100, 100)]
    [InlineData(101, null)]
    [InlineData(-1, null)]
    [InlineData("80", null)]
    public void Battery_value(object value, int? expected) => Assert.Equal(expected, BluetoothLogic.Battery(value));

    [Fact]
    public void Battery_null() => Assert.Null(BluetoothLogic.Battery(null));

    [Fact]
    public void Describe_connected_with_battery() => Assert.Equal("WH-1000XM4 已連線 · 80%", BluetoothLogic.Describe(" WH-1000XM4 ", true, 80));

    [Fact]
    public void Describe_connected_without_battery() => Assert.Equal("Speaker 已連線", BluetoothLogic.Describe("Speaker", true, null));

    [Fact]
    public void Describe_disconnected() => Assert.Equal("Buds 已中斷連線", BluetoothLogic.Describe("Buds", false, 50));

    [Fact]
    public void Describe_no_name() => Assert.Equal("藍牙裝置 已連線", BluetoothLogic.Describe("", true, null));

    [Theory]
    [InlineData(25, 20, true)]
    [InlineData(null, 15, true)]
    [InlineData(20, 18, false)]   // 已經低過了,不要再提示
    [InlineData(30, 25, false)]
    [InlineData(30, null, false)]
    public void Crossed_low(int? before, int? now, bool expected) => Assert.Equal(expected, BluetoothLogic.CrossedLow(before, now, 20));

    [Fact]
    public void Only_audio_by_default()
    {
        var headphones = new BtDevice { Id = "a", Classic = true, Major = 4 };
        var mouse = new BtDevice { Id = "b", Classic = true, Major = 5 };
        var le = new BtDevice { Id = "c", Classic = false };
        Assert.True(BluetoothLogic.Interesting(headphones, all: false));
        Assert.False(BluetoothLogic.Interesting(mouse, all: false));
        Assert.False(BluetoothLogic.Interesting(le, all: false));
        Assert.True(BluetoothLogic.Interesting(mouse, all: true));
        Assert.True(BluetoothLogic.Interesting(le, all: true));
    }
}
