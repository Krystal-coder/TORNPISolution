using System.IO;
using TORNPISolution.Service.Devices;
using TORNPISolution.Share.Models;
using Xunit;

namespace TORNPISolution.Tests;

public class SlqBurnerTests
{
    [Fact]
    public void CheckArguments_RequiresToolFirmwareAndPort()
    {
        var settings = new SlqFlashSettings();
        Assert.Contains("slq.exe", SlqBurner.CheckArguments(settings, 1)!);

        var tool = Path.GetTempFileName();   // 借一个真实存在的临时文件充当 slq.exe
        try
        {
            settings.ToolPath = tool;
            Assert.Contains("固件", SlqBurner.CheckArguments(settings, 1)!);

            settings.FirmwarePath = tool;
            Assert.Contains("串口", SlqBurner.CheckArguments(settings, 1)!);

            settings.PortName = "COM16";
            Assert.Null(SlqBurner.CheckArguments(settings, 1));
        }
        finally
        {
            File.Delete(tool);
        }
    }

    [Fact]
    public void CheckArguments_DoesNotRequireFirmwareWhenImportDisabled()
    {
        var tool = Path.GetTempFileName();
        try
        {
            var settings = new SlqFlashSettings
            {
                ToolPath = tool,
                PortName = "COM16",
                ImportBeforeBurn = false,
            };
            Assert.Null(SlqBurner.CheckArguments(settings, 8));
        }
        finally
        {
            File.Delete(tool);
        }
    }

    [Fact]
    public void CheckArguments_RequiresAtLeastOneChannel()
        => Assert.Contains("通道", SlqBurner.CheckArguments(new SlqFlashSettings { ToolPath = "x" }, 0)!);

    [Fact]
    public void BuildArguments_IncludesChannelsCoreImportAndJson()
    {
        var settings = new SlqFlashSettings
        {
            ToolPath = @"C:\tools\slq.exe",
            FirmwarePath = @"C:\fw\app v1.bin",
            PortName = "COM16",
            BaudRate = 4000000,
            Core = "m3",
            ImportBeforeBurn = true,
            BurnTimeoutSeconds = 120,
        };

        var args = SlqBurner.BuildArguments(settings, new[] { 3, 1, 2 });

        Assert.Contains("burn -p COM16", args);
        Assert.Contains("--ch 1,2,3", args);              // 去重并升序
        Assert.Contains("--core m3", args);
        Assert.Contains("--import --m3 \"C:\\fw\\app v1.bin\"", args);   // 带空格的路径要加引号
        Assert.Contains("--burn-timeout 120", args);
        Assert.EndsWith("--json", args);
    }

    [Fact]
    public void BuildArguments_OmitsImportAndBaudWhenDisabled()
    {
        var settings = new SlqFlashSettings
        {
            PortName = "COM3",
            Core = "dsp",
            ImportBeforeBurn = false,
            BaudRate = 0,
            BurnTimeoutSeconds = 60,
        };

        var args = SlqBurner.BuildArguments(settings, new[] { 8 });

        Assert.DoesNotContain("--import", args);
        Assert.DoesNotContain("-b ", args);
        Assert.Contains("--ch 8", args);
        Assert.Contains("--core dsp", args);
    }
}
