using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using CtaDotNet.Services;
using CtaDotNet.Models;
using CtaDotNet.Enums;

namespace AssemblyLineTester.Services
{
    public class InstrumentService
    {
        private const string ServerIPandPort = "127.0.0.1:55555";
        private const string UserName = "Master Login";
        private const string Password = "";
        // CtaService.Learn/ComplexLearn hardcode 60s internally; large harnesses (400+ wires) need much longer.
        private const int LearnCommandTimeoutMillis = 1_800_000;

        private static readonly CtaService _service = new();
        private static short _connectionId = -1;
        private static readonly object _lockObj = new();

        public bool IsConnected => _connectionId != -1;
        public short ConnectionId => _connectionId;
        public string LastLearnErrorMessage { get; private set; } = string.Empty;

        public bool Connect()
        {
            lock (_lockObj)
            {
                if (IsConnected) return true;
                Debug.WriteLine("Connecting ..."); 
                try
                {
                    var connectionResult = _service.Connect(ServerIPandPort, UserName, Password);
                    if (connectionResult.DllCallResult == CtaCommandResultCode.Success)
                    {
                        _connectionId = connectionResult.FunctionResult;
                        Debug.WriteLine($"succes code : {_connectionId}");
                        return true;
                    }
                    _connectionId = -1;

                    Debug.WriteLine($"failed code : {_connectionId}");
                    return false;
                }
                catch
                {
                    _connectionId = -1;
                    return false;
                }
            }
        }

        public void Disconnect()
        {
            DisconnectInternal(waitForCompletion: false);
        }

        public static void Shutdown()
        {
            StopMonitoring();
            DisconnectInternal(waitForCompletion: true);
            TerminateEasyWire();
        }

        public static void TerminateEasyWire()
        {
            try
            {
                var processes = Process.GetProcessesByName("easywire");
                foreach (var process in processes)
                {
                    try
                    {
                        process.Kill();
                        process.WaitForExit(3000);
                        try
                        {
                            new SystemLogService().Log(
                                AssemblyLineTester.Models.SystemLog.LogSeverity.Info,
                                "Instrument",
                                "Cirris Tester API Terminated",
                                "Terminated running Cirris Tester API / Easy Wire on application shutdown.",
                                SessionManager.CurrentUser?.Username ?? "-");
                        }
                        catch { }
                        FileLogService.Info("Instrument", "Terminated running Cirris Tester API / Easy Wire on application shutdown.");
                    }
                    catch (Exception ex)
                    {
                        try
                        {
                            new SystemLogService().Log(
                                AssemblyLineTester.Models.SystemLog.LogSeverity.Warning,
                                "Instrument",
                                "Failed Terminating Cirris Tester API",
                                $"Failed to terminate running Cirris Tester API on shutdown: {ex.Message}",
                                SessionManager.CurrentUser?.Username ?? "-");
                        }
                        catch { }
                        FileLogService.Warn("Instrument", $"Failed to terminate running Cirris Tester API on shutdown: {ex.Message}");
                    }
                    finally
                    {
                        process.Dispose();
                    }
                }
            }
            catch (Exception ex)
            {
                FileLogService.Warn("Instrument", $"Error checking EasyWire processes on shutdown: {ex.Message}");
            }
        }

        private static void DisconnectInternal(bool waitForCompletion)
        {
            short idToDisconnect = -1;
            lock (_lockObj)
            {
                if (_connectionId != -1)
                {
                    idToDisconnect = _connectionId;
                    _connectionId = -1;
                    if (IsOnline)
                    {
                        IsOnline = false;
                        try { OnConnectionStatusChanged?.Invoke(false); } catch { }
                    }
                }
            }

            if (idToDisconnect != -1)
            {
                var task = System.Threading.Tasks.Task.Run(() =>
                {
                    lock (_lockObj)
                    {
                        try
                        {
                            _service.Disconnect(idToDisconnect, true);
                        }
                        catch
                        {
                        }
                    }
                });

                if (waitForCompletion)
                {
                    try
                    {
                        task.Wait(1000);
                    }
                    catch
                    {
                    }
                }
            }
        }

        public static bool IsOnline { get; private set; }
        public static event Action<bool>? OnConnectionStatusChanged;
        private static System.Threading.CancellationTokenSource? _monitorCts;

        public static void StartMonitoring()
        {
            _monitorCts?.Cancel();
            _monitorCts = new System.Threading.CancellationTokenSource();
            var token = _monitorCts.Token;

            System.Threading.Tasks.Task.Run(async () =>
            {
                var service = new InstrumentService();
                while (!token.IsCancellationRequested)
                {
                    bool currentStatus = await service.CheckConnectionStatusAsync();

                    if (currentStatus != IsOnline)
                    {
                        IsOnline = currentStatus;
                        OnConnectionStatusChanged?.Invoke(IsOnline);
                    }

                    await System.Threading.Tasks.Task.Delay(60000, token);
                }
            }, token);
        }

        public static void StopMonitoring()
        {
            _monitorCts?.Cancel();
        }

        public async System.Threading.Tasks.Task<bool> CheckConnectionStatusAsync()
        {
            if (_connectionId == -1)
            {
                return false;
            }
            try
            {
                var checkTask = System.Threading.Tasks.Task.Run(() =>
                {
                    bool lockAcquired = false;
                    try
                    {
                        System.Threading.Monitor.TryEnter(_lockObj, 500, ref lockAcquired);
                        if (lockAcquired)
                        {
                            var readyRes = _service.ServerReady(_connectionId);
                            if (readyRes == null || readyRes.DllCallResult != CtaCommandResultCode.Success || !readyRes.FunctionResult)
                            {
                                return false;
                            }

                            var infoRes = _service.GetServerInformation(_connectionId);
                            return infoRes != null && infoRes.DllCallResult == CtaCommandResultCode.Success && !string.IsNullOrWhiteSpace(infoRes.Result);
                        }
                        else
                        {
                            // Lock is held by an active test operation (e.g. testing 30+ wires).
                            // The connection is alive and actively processing measurements.
                            return _connectionId != -1;
                        }
                    }
                    catch
                    {
                        return false;
                    }
                    finally
                    {
                        if (lockAcquired)
                        {
                            System.Threading.Monitor.Exit(_lockObj);
                        }
                    }
                });

                var completedTask = await System.Threading.Tasks.Task.WhenAny(checkTask, System.Threading.Tasks.Task.Delay(3000));

                if (completedTask == checkTask)
                {
                    bool isReady = await checkTask;
                    if (!isReady)
                    {
                        Disconnect();
                        return false;
                    }
                    return true;
                }
                else
                {
                    // Timed out waiting - do not disconnect if a test is busy running.
                    return _connectionId != -1;
                }
            }
            catch
            {
                return _connectionId != -1;
            }
        }

        public CtaStringResult GetTestProgram(string testName)
        {
            if (!IsConnected) return null!;
            lock (_lockObj)
            {
                try
                {
                    return _service.GetTest(_connectionId, testName);
                }
                catch
                {
                    return null!;
                }
            }
        }

        public double GetContinuityResistance()
        {
            if (!IsConnected) return 0.0;
            lock (_lockObj)
            {
                try
                {
                    var result = _service.GetParameters(_connectionId);
                    if (result == null || result.DllCallResult != CtaCommandResultCode.Success || string.IsNullOrEmpty(result.Result))
                    {
                        return 0.0;
                    }

                    var lines = result.Result.Split(new[] { "\r\n", "\r", "\n" }, StringSplitOptions.RemoveEmptyEntries);
                    foreach (var line in lines)
                    {
                        if (line.Contains("CONNECTION RESIS", StringComparison.OrdinalIgnoreCase))
                        {
                            string valuePart = line.Replace("CONNECTION RESIS", "", StringComparison.OrdinalIgnoreCase).Trim();
                            string numericStr = string.Empty;
                            foreach (char c in valuePart)
                            {
                                if (char.IsDigit(c) || c == '.' || c == '-' || c == '+')
                                {
                                    numericStr += c;
                                }
                            }

                            if (double.TryParse(numericStr, System.Globalization.CultureInfo.InvariantCulture, out double val))
                            {
                                return val;
                            }
                        }
                    }
                }
                catch
                {
                }
                return 0.0;
            }
        }

        public CtaCommandResultCode PutTestProgram(string testName, string testText, bool setAsActive = true)
        {
            if (!IsConnected) return (CtaCommandResultCode.ConnectionFailed);
            lock (_lockObj)
            {
                try
                {
                    return _service.PutTest(_connectionId, testName, testText, setAsActive);
                }
                catch
                {
                    return (CtaCommandResultCode.UnknownError);
                }
            }
        }

        public CtaTestResult RunSingleTest(bool runHipot, bool runShorts)
        {
            if (!IsConnected) return new CtaTestResult { DllCallResult = CtaCommandResultCode.ConnectionFailed };
            lock (_lockObj)
            {
                try
                {
                    return _service.SingleTest(_connectionId, runHipot, runShorts);
                }
                catch
                {
                    return new CtaTestResult { DllCallResult = CtaCommandResultCode.UnknownError };
                }
            }
        }

        public DllDualValueReturnObject<CtaTestErrorResult> GetTestErrors()
        {
            if (!IsConnected) return new DllDualValueReturnObject<CtaTestErrorResult> { DllCallResult = CtaCommandResultCode.ConnectionFailed };
            lock (_lockObj)
            {
                try
                {
                    return _service.GetTestErrors(_connectionId);
                }
                catch
                {
                    return new DllDualValueReturnObject<CtaTestErrorResult> { DllCallResult = CtaCommandResultCode.UnknownError };
                }
            }
        }

        public DllDualValueReturnObject<CtaMeasuredValuesResult> GetMeasuredValues()
        {
            if (!IsConnected) return new DllDualValueReturnObject<CtaMeasuredValuesResult> { DllCallResult = CtaCommandResultCode.ConnectionFailed };
            lock (_lockObj)
            {
                try
                {
                    return _service.GetMeasuredValues(_connectionId);
                }
                catch
                {
                    return null!;
                }
            }
        }

        // Reads system information from the connected CTA Server.
        public CtaStringResult GetServerInformation()
        {
            if (!IsConnected) return new CtaStringResult { DllCallResult = CtaCommandResultCode.ConnectionFailed };
            lock (_lockObj)
            {
                try
                {
                    return _service.GetServerInformation(_connectionId);
                }
                catch
                {
                    return new CtaStringResult { DllCallResult = CtaCommandResultCode.ConnectionFailed };
                }
            }
        }

        // Starts a learn operation on the instrument for the given test name.
        public CtaCommandResultCode LearnConnection(string testName = "")
        {
            return ExecuteLearnWithExtendedTimeout(
                CtaCommandType.Learn,
                "CtaDotNet.Models.CtaModels._CtaConnectionIdAndStringInputModel",
                model =>
                {
                    SetModelProperty(model, "ConnectionID", _connectionId);
                    SetModelProperty(model, "InputString", testName);
                },
                () => _service.Learn(_connectionId, testName));
        }

        public CtaCommandResultCode LearnComplexConnection(string testName, byte component)
        {
            return ExecuteLearnWithExtendedTimeout(
                CtaCommandType.ComplexLearn,
                "CtaDotNet.Models.CtaModels._CtaComplexLearnInputModel",
                model =>
                {
                    SetModelProperty(model, "ConnectionID", _connectionId);
                    SetModelProperty(model, "TestName", testName);
                    SetModelProperty(model, "Components", component);
                },
                () => _service.ComplexLearn(_connectionId, testName, component));
        }

        private CtaCommandResultCode ExecuteLearnWithExtendedTimeout(
            CtaCommandType commandType,
            string inputModelTypeName,
            Action<object> populateInput,
            Func<CtaCommandResultCode> fallbackCall)
        {
            LastLearnErrorMessage = string.Empty;
            if (!IsConnected) return (CtaCommandResultCode)(-1);

            lock (_lockObj)
            {
                try
                {
                    if (TrySendCtaCommandWithTimeout(commandType, inputModelTypeName, populateInput, LearnCommandTimeoutMillis, out var extendedResult))
                    {
                        return extendedResult;
                    }

                    FileLogService.Warn("Instrument", $"Extended learn timeout dispatch unavailable for {commandType}; falling back to default CtaService call.");
                    return fallbackCall();
                }
                catch (TargetInvocationException ex)
                {
                    Exception inner = ex.InnerException ?? ex;
                    LastLearnErrorMessage = inner.Message;
                    FileLogService.Error("Instrument", $"{commandType} failed: {inner.Message}", inner);
                    return (CtaCommandResultCode)(-2);
                }
                catch (Exception ex)
                {
                    LastLearnErrorMessage = ex.Message;
                    FileLogService.Error("Instrument", $"{commandType} failed: {ex.Message}", ex);
                    return (CtaCommandResultCode)(-2);
                }
            }
        }

        // Bypasses CtaService.Learn/ComplexLearn's hardcoded 60s timeout via CtaDllService.SendDllRequest while staying on its worker queue.
        private static bool TrySendCtaCommandWithTimeout(
            CtaCommandType commandType,
            string inputModelTypeName,
            Action<object> populateInput,
            int timeoutMillis,
            out CtaCommandResultCode result)
        {
            result = (CtaCommandResultCode)(-2);

            Type serviceType = typeof(CtaService);
            Assembly ctaAssembly = serviceType.Assembly;
            const BindingFlags anyInstance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

            MethodInfo? healthCheck = serviceType.GetMethod("DllHealthCheck", anyInstance);
            FieldInfo? dllServiceField = serviceType.GetField("_dllService", anyInstance);
            Type? inputModelType = ctaAssembly.GetType(inputModelTypeName);

            if (healthCheck == null || dllServiceField == null || inputModelType == null)
            {
                return false;
            }

            object? dllService = dllServiceField.GetValue(_service);
            if (dllService == null)
            {
                return false;
            }

            MethodInfo? sendDllRequest = dllService.GetType().GetMethod("SendDllRequest", anyInstance);
            if (sendDllRequest == null)
            {
                return false;
            }

            healthCheck.Invoke(_service, null);

            object? inputModel = Activator.CreateInstance(inputModelType);
            if (inputModel == null)
            {
                return false;
            }

            populateInput(inputModel);

            string? rawResult = sendDllRequest.Invoke(dllService, new object[] { commandType, inputModel, timeoutMillis }) as string;
            if (string.IsNullOrWhiteSpace(rawResult) || !short.TryParse(rawResult, NumberStyles.Integer, CultureInfo.InvariantCulture, out short code))
            {
                return false;
            }

            result = (CtaCommandResultCode)code;
            return true;
        }

        private static void SetModelProperty(object model, string propertyName, object? value)
        {
            PropertyInfo? prop = model.GetType().GetProperty(propertyName, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            if (prop == null)
            {
                throw new MissingMemberException(model.GetType().FullName, propertyName);
            }
            prop.SetValue(model, value);
        }

        public CtaStringResult GetLearnedConnection(string testName = "")
        {
            if (!IsConnected) return new CtaStringResult { DllCallResult = CtaCommandResultCode.ConnectionFailed };
            lock (_lockObj)
            {
                try
                {
                    return _service.GetTest(_connectionId, testName);
                }
                catch (Exception ex)
                {
                    FileLogService.Warn("Instrument", $"GetLearnedConnection failed: {ex.Message}");
                    return new CtaStringResult { DllCallResult = CtaCommandResultCode.ConnectionFailed };
                }
            }
        }

        public CtaStringResult GetLastError()
        {
            if (!IsConnected) return new CtaStringResult { DllCallResult = CtaCommandResultCode.ConnectionFailed };
            lock (_lockObj)
            {
                try
                {
                    return _service.GetLastError(_connectionId);
                }
                catch (Exception ex)
                {
                    FileLogService.Warn("Instrument", $"GetLastError failed: {ex.Message}");
                    return new CtaStringResult { DllCallResult = CtaCommandResultCode.ConnectionFailed };
                }
            }
        }

        // Cancels whatever the instrument is currently running.
        public CtaCommandResultCode Abort()
        {
            if (!IsConnected) return (CtaCommandResultCode)(-1);
            try
            {
                // Must not lock _lockObj here: SingleTest or Learn holds _lockObj while
                // executing on the hardware. Cirris CtaService.Abort is designed to be called
                // concurrently from another thread to signal the CTA server to halt immediately.
                var res = _service.Abort(_connectionId);
                return res != null ? res.DllCallResult : (CtaCommandResultCode)(-2);
            }
            catch
            {
                return (CtaCommandResultCode)(-2);
            }
        }

        public CtaInstructionResult GetRessistance(string Point1, string Point2)
        {
            if (!IsConnected) return new CtaInstructionResult { DllCallResult = CtaCommandResultCode.ConnectionFailed };
            lock (_lockObj)
            {
                try
                {
                    return _service.Resistance(_connectionId, Point1, Point2);
                }
                catch
                {
                    return new CtaInstructionResult { DllCallResult = CtaCommandResultCode.ConnectionFailed };
                }
            }
        }

        public CtaInstructionResult GetCapacitance(string Point1, string Point2)
        {
            if (!IsConnected) return new CtaInstructionResult { DllCallResult = CtaCommandResultCode.ConnectionFailed };
            lock (_lockObj)
            {
                try
                {
                    return _service.Capacitance(_connectionId, Point1, Point2);
                }
                catch
                {
                    return new CtaInstructionResult { DllCallResult = CtaCommandResultCode.ConnectionFailed };
                }
            }
        }

        public CtaDiodeResult GetDiode(string Point1, string Point2)
        {
            if (!IsConnected) return new CtaDiodeResult { DllCallResult = CtaCommandResultCode.ConnectionFailed };
            lock (_lockObj)
            {
                try
                {
                    return _service.Diode(_connectionId, Point1, Point2);
                }
                catch
                {
                    return new CtaDiodeResult { DllCallResult = CtaCommandResultCode.ConnectionFailed };
                }
            }
        }

        public CtaBoolResult GetTwistedPair(string Point1, string Point2)
        {
            if (!IsConnected) return new CtaBoolResult { DllCallResult = CtaCommandResultCode.ConnectionFailed };
            lock (_lockObj)
            {
                try
                {
                    return _service.TwistedPair(_connectionId, Point1, Point2);
                }
                catch
                {
                    return new CtaBoolResult { DllCallResult = CtaCommandResultCode.ConnectionFailed };
                }
            }
        }
    }
}
