using System.Diagnostics;
using System.Management;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text.Json;
using LibreHardwareMonitor.Hardware;
using Microsoft.Win32;

namespace OsuPlayer.Game.Logging
{
    /// <summary>
    /// 训练界面的机器信息采集：CPU 型号/逻辑线程、系统 CPU 占用、进程内存、CPU 温度。
    ///
    /// 温度按四个来源依次尝试，取到值就停：
    /// 1. LibreHardwareMonitor（与 SystemMonitor 项目同一方案）：读 CPU Package / 核心温度，
    ///    最准，但需要 PawnIO 内核驱动，只有管理员权限能加载；普通权限下传感器值为 null。
    /// 2. SystemMonitor 项目暴露的本地接口 <c>http://127.0.0.1:52081/api/temperature</c>：
    ///    那个插件若以管理员身份运行，播放器即使不提权也能拿到核心温度。
    /// 3. WMI <c>root\WMI:MSAcpi_ThermalZoneTemperature</c>（0.1K）。
    /// 4. ACPI 热区性能计数器（普通权限可读，但读数是主板热区，明显低于核心温度）。
    /// 3、4 都是免驱动途径，所以放在最后兜底。
    ///
    /// CPU 占用用 <c>GetSystemTimes</c> 差分；CPU 型号读注册表，与任务管理器同源。
    /// </summary>
    [SupportedOSPlatform("windows")]
    public sealed class SystemMonitor : IDisposable
    {
        private static readonly Process current = Process.GetCurrentProcess();

        private static readonly HttpClient metricsClient = new() { Timeout = TimeSpan.FromMilliseconds(500) };

        private readonly string cpuName;
        private readonly object gate = new();

        private long previousIdle;
        private long previousKernel;
        private long previousUser;
        private bool hasPreviousSample;

        private double cpuUsage;
        private double? temperature;
        private string? temperatureSource;
        private int temperatureFailures;
        private bool temperatureUnavailable;
        private bool temperatureSampling;
        private DateTime nextTemperatureSample = DateTime.MinValue;

        private Computer? hardware;
        private bool hardwareUnavailable;
        private int hardwareNullReads;

        public SystemMonitor()
        {
            cpuName = readCpuName();
        }

        public string CpuName => cpuName;

        public int LogicalProcessors => Environment.ProcessorCount;

        public long WorkingSetBytes => current.WorkingSet64;

        public double? Temperature
        {
            get
            {
                lock (gate)
                    return temperature;
            }
        }

        public bool TemperatureUnavailable
        {
            get
            {
                lock (gate)
                    return temperatureUnavailable;
            }
        }

        /// <summary>
        /// 温度来源，用于界面标注：「核心」= LibreHardwareMonitor / SystemMonitor 接口，
        /// 「ACPI 热区」= 主板热区（可能明显低于核心温度）。
        /// </summary>
        public string? TemperatureSource
        {
            get
            {
                lock (gate)
                    return temperatureSource;
            }
        }

        /// <summary>每次界面刷新（约 1 秒）调用一次，采集开销只有两次系统调用。</summary>
        public void Sample()
        {
            sampleCpu();

            lock (gate)
            {
                if (temperatureUnavailable || temperatureSampling || DateTime.UtcNow < nextTemperatureSample)
                    return;

                temperatureSampling = true;
                nextTemperatureSample = DateTime.UtcNow.AddSeconds(5);
            }

            _ = Task.Run(sampleTemperature);
        }

        /// <summary>当前 CPU 占用率（0..1），由两次 <see cref="Sample"/> 的差值给出。</summary>
        public double CpuUsage
        {
            get
            {
                lock (gate)
                    return cpuUsage;
            }
        }

        private void sampleCpu()
        {
            if (!GetSystemTimes(out long idle, out long kernel, out long user))
                return;

            lock (gate)
            {
                if (!hasPreviousSample)
                {
                    previousIdle = idle;
                    previousKernel = kernel;
                    previousUser = user;
                    hasPreviousSample = true;
                    return;
                }

                long idleDelta = idle - previousIdle;
                long kernelDelta = kernel - previousKernel;
                long userDelta = user - previousUser;

                previousIdle = idle;
                previousKernel = kernel;
                previousUser = user;

                // kernel 的差分里已经包含 idle。
                long busyDelta = kernelDelta + userDelta - idleDelta;
                long totalDelta = kernelDelta + userDelta;

                if (totalDelta > 0)
                    cpuUsage = Math.Clamp((double)busyDelta / totalDelta, 0, 1);
            }
        }

        private void sampleTemperature()
        {
            try
            {
                (double? reading, string source) = readTemperature();

                lock (gate)
                {
                    if (reading is double value)
                    {
                        temperature = value;
                        temperatureSource = source;
                        temperatureFailures = 0;
                    }
                    else if (++temperatureFailures >= 2)
                    {
                        temperatureUnavailable = true;
                    }
                }
            }
            catch (Exception)
            {
                lock (gate)
                {
                    if (++temperatureFailures >= 2)
                        temperatureUnavailable = true;
                }
            }
            finally
            {
                lock (gate)
                    temperatureSampling = false;
            }
        }

        private (double? Value, string Source) readTemperature()
        {
            if (readHardwareTemperature() is double hardwareValue)
                return (hardwareValue, "核心");

            if (readSystemMonitorApiTemperature() is double apiValue)
                return (apiValue, "SystemMonitor");

            return readWmiTemperature();
        }

        /// <summary>
        /// LibreHardwareMonitor：与 SystemMonitor 项目相同的读法，优先 CPU Package，其次
        /// Core Average/Core Max，再次各核心最大值。驱动未加载时传感器值为 null。
        /// </summary>
        private double? readHardwareTemperature()
        {
            if (hardwareUnavailable)
                return null;

            try
            {
                if (hardware is null)
                {
                    var computer = new Computer { IsCpuEnabled = true };
                    computer.Open();
                    hardware = computer;
                }

                double? best = null;

                foreach (IHardware item in hardware.Hardware)
                {
                    if (item.HardwareType != HardwareType.Cpu)
                        continue;

                    item.Update();

                    foreach (IHardware sub in item.SubHardware)
                        sub.Update();

                    best ??= selectHardwareTemperature(item);
                }

                // 普通权限下 PawnIO 驱动装不上，传感器会一直返回 null；连续几次读不到就停用，
                // 免得每 5 秒白跑一次硬件枚举。
                if (best is null)
                {
                    if (++hardwareNullReads >= 3)
                        hardwareUnavailable = true;
                }
                else
                {
                    hardwareNullReads = 0;
                }

                return best;
            }
            catch (Exception)
            {
                hardwareUnavailable = true;
                return null;
            }
        }

        private static double? selectHardwareTemperature(IHardware item)
        {
            var sensors = new List<ISensor>();
            collectTemperatureSensors(item, sensors);

            if (sensors.Count == 0)
                return null;

            ISensor? package = sensors.FirstOrDefault(sensor =>
                sensor.Name.Contains("Package", StringComparison.OrdinalIgnoreCase));
            if (package?.Value is { } packageValue)
                return packageValue;

            ISensor? average = sensors.FirstOrDefault(sensor =>
                sensor.Name.Contains("Core Average", StringComparison.OrdinalIgnoreCase) ||
                sensor.Name.Contains("Core Max", StringComparison.OrdinalIgnoreCase));
            if (average?.Value is { } averageValue)
                return averageValue;

            var cores = sensors
                .Where(sensor => sensor.Name.Contains("Core", StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (cores.Count > 0)
                return cores.Max(sensor => sensor.Value!.Value);

            return sensors.Max(sensor => sensor.Value!.Value);
        }

        private static void collectTemperatureSensors(IHardware item, List<ISensor> result)
        {
            // 「Distance to TjMax」也是温度类传感器，但数值是距结温的余量，必须排除。
            result.AddRange(item.Sensors.Where(sensor =>
                sensor.SensorType == SensorType.Temperature &&
                !sensor.Name.Contains("Distance", StringComparison.OrdinalIgnoreCase) &&
                sensor.Value is > 0 and < 150));

            foreach (IHardware sub in item.SubHardware)
                collectTemperatureSensors(sub, result);
        }

        /// <summary>
        /// SystemMonitor 插件（ClassIsland）的本地只读接口，127.0.0.1 上仅监听本机。
        /// 插件以管理员身份运行时，播放器不提权也能拿到核心温度。
        /// </summary>
        private static double? readSystemMonitorApiTemperature()
        {
            try
            {
                string json = metricsClient
                    .GetStringAsync("http://127.0.0.1:52081/api/temperature")
                    .GetAwaiter()
                    .GetResult();

                using JsonDocument document = JsonDocument.Parse(json);

                if (document.RootElement.TryGetProperty("cpuTemperatureCelsius", out JsonElement element) &&
                    element.ValueKind == JsonValueKind.Number &&
                    element.GetDouble() is > 0 and < 150)
                {
                    return element.GetDouble();
                }
            }
            catch (Exception)
            {
                // 插件没运行、端口未监听或超时：直接走下一级。
            }

            return null;
        }

        private static (double? Value, string Source) readWmiTemperature()
        {
            double? direct = queryTemperature(@"root\WMI",
                "SELECT CurrentTemperature FROM MSAcpi_ThermalZoneTemperature", "CurrentTemperature");

            if (direct is not null)
                return (direct, "ACPI 热区");

            // 部分笔记本（含本机的 Intel Ultra 7 255HX）不允许普通权限读 MSAcpi_ThermalZoneTemperature
            // （返回「拒绝访问」），但同源的性能计数器类可以读，精度同样是 0.1K。
            double? counter = queryTemperature(@"root\CIMV2",
                "SELECT HighPrecisionTemperature FROM Win32_PerfFormattedData_Counters_ThermalZoneInformation",
                "HighPrecisionTemperature");

            return (counter, "ACPI 热区");
        }

        private static double? queryTemperature(string scope, string query, string property)
        {
            try
            {
                using var searcher = new ManagementObjectSearcher(scope, query);
                using ManagementObjectCollection results = searcher.Get();
                double best = double.MinValue;

                foreach (ManagementBaseObject item in results)
                {
                    // WMI 返回 0.1 开尔文。
                    double celsius = Convert.ToDouble(item[property]) / 10.0 - 273.15;

                    if (celsius > 10 && celsius < 120 && celsius > best)
                        best = celsius;
                }

                return best == double.MinValue ? null : best;
            }
            catch (Exception)
            {
                // 主板不暴露对应的 WMI 类时会抛 ManagementException / COMException / UnauthorizedAccess。
                return null;
            }
        }

        private static string readCpuName()
        {
            try
            {
                object? value = Registry.GetValue(
                    @"HKEY_LOCAL_MACHINE\HARDWARE\DESCRIPTION\System\CentralProcessor\0",
                    "ProcessorNameString", null);

                if (value is string name && !string.IsNullOrWhiteSpace(name))
                    return name.Trim();
            }
            catch (Exception)
            {
                // 注册表被策略限制时退回环境变量。
            }

            return Environment.GetEnvironmentVariable("PROCESSOR_IDENTIFIER") ?? "未知";
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetSystemTimes(out long idleTime, out long kernelTime, out long userTime);

        public void Dispose()
        {
            Computer? computer = hardware;
            hardware = null;

            try
            {
                computer?.Close();
            }
            catch (Exception)
            {
                // 驱动卸载失败不影响退出。
            }
        }
    }
}
