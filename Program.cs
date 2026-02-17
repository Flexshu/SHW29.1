#pragma warning disable

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;

class Config
{
    public bool StatisticsEnabled { get; set; } = false;
    public bool ModerationEnabled { get; set; } = false;
    public string ReportPath { get; set; } = "report.txt";
    public string ModerationReportPath { get; set; } = "moderation_report.txt";
    public List<string> BannedWords { get; set; } = new List<string>();
    public List<string> BannedProcesses { get; set; } = new List<string>();
}

class Program
{
    static Config config = new Config();
    static string configPath = "config.json";
    static string currentWord = "";
    static object fileLock = new object();
    static bool monitoring = false;

    delegate IntPtr CGEventTapCallBack(IntPtr proxy, CGEventType type, IntPtr eventRef, IntPtr userInfo);
    static CGEventTapCallBack callbackDelegate;

    enum CGEventType : uint { KeyDown = 10 }
    enum CGEventTapLocation : uint { HIDEventTap = 0 }
    enum CGEventTapPlacement : uint { HeadInsertEventTap = 0 }
    enum CGEventTapOptions : uint { DefaultTap = 0 }

    [DllImport("/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics")]
    static extern IntPtr CGEventTapCreate(CGEventTapLocation tap, CGEventTapPlacement place, CGEventTapOptions options, ulong eventsOfInterest, CGEventTapCallBack callback, IntPtr userInfo);

    [DllImport("/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation")]
    static extern IntPtr CFMachPortCreateRunLoopSource(IntPtr allocator, IntPtr tap, int order);

    [DllImport("/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation")]
    static extern void CFRunLoopAddSource(IntPtr rl, IntPtr source, IntPtr mode);

    [DllImport("/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation")]
    static extern IntPtr CFRunLoopGetCurrent();

    [DllImport("/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation")]
    static extern void CFRunLoopRun();

    [DllImport("/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation")]
    static extern void CFRunLoopStop(IntPtr rl);

    [DllImport("/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics")]
    static extern long CGEventGetIntegerValueField(IntPtr eventRef, int field);

    static readonly IntPtr kCFRunLoopDefaultMode = Marshal.StringToHGlobalAnsi("kCFRunLoopDefaultMode");
    static IntPtr runLoop;

    static void Main(string[] args)
    {
        LoadConfig();

        bool exit = false;
        while (!exit)
        {
            Console.WriteLine("=== Monitor App ===");
            Console.WriteLine("1. Settings");
            Console.WriteLine("2. Start monitoring");
            Console.WriteLine("3. View report");
            Console.WriteLine("4. Exit");
            Console.Write("Choose mode: ");

            string choice = Console.ReadLine();

            if (choice == "1") RunSettings();
            else if (choice == "2") RunMonitoring();
            else if (choice == "3") RunReport();
            else if (choice == "4") exit = true;
            else Console.WriteLine("Invalid choice.");
        }
    }

    static void LoadConfig()
    {
        if (File.Exists(configPath))
        {
            string json = File.ReadAllText(configPath);
            config = JsonSerializer.Deserialize<Config>(json) ?? new Config();
        }
    }

    static void SaveConfig()
    {
        string json = JsonSerializer.Serialize(config, new JsonSerializerOptions { WriteIndented = true });
        File.WriteAllText(configPath, json);
    }

    static void RunSettings()
    {
        Console.WriteLine("\n--- Settings ---");

        Console.Write($"Enable keylogging statistics? (y/n) [{(config.StatisticsEnabled ? "y" : "n")}]: ");
        string inp = Console.ReadLine();
        if (inp == "y") config.StatisticsEnabled = true;
        else if (inp == "n") config.StatisticsEnabled = false;

        Console.Write($"Enable moderation? (y/n) [{(config.ModerationEnabled ? "y" : "n")}]: ");
        inp = Console.ReadLine();
        if (inp == "y") config.ModerationEnabled = true;
        else if (inp == "n") config.ModerationEnabled = false;

        Console.Write($"Report file path [{config.ReportPath}]: ");
        inp = Console.ReadLine();
        if (!string.IsNullOrWhiteSpace(inp)) config.ReportPath = inp;

        Console.Write($"Moderation report file path [{config.ModerationReportPath}]: ");
        inp = Console.ReadLine();
        if (!string.IsNullOrWhiteSpace(inp)) config.ModerationReportPath = inp;

        Console.WriteLine("Enter banned words (comma separated): ");
        inp = Console.ReadLine();
        if (!string.IsNullOrWhiteSpace(inp))
            config.BannedWords = new List<string>(inp.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));

        Console.WriteLine("Enter banned process names (comma separated, without .exe): ");
        inp = Console.ReadLine();
        if (!string.IsNullOrWhiteSpace(inp))
            config.BannedProcesses = new List<string>(inp.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));

        SaveConfig();
        Console.WriteLine("Settings saved.");
    }

    static void RunMonitoring()
    {
        Console.WriteLine("\nMonitoring started. Press Enter to stop.");
        monitoring = true;

        Thread processThread = new Thread(ProcessMonitorLoop);
        processThread.IsBackground = true;
        processThread.Start();

        if (config.StatisticsEnabled || config.ModerationEnabled)
        {
            Thread keyThread = new Thread(StartKeyTap);
            keyThread.IsBackground = true;
            keyThread.Start();
        }

        Console.ReadLine();
        monitoring = false;
        if (runLoop != IntPtr.Zero) CFRunLoopStop(runLoop);
        Console.WriteLine("Monitoring stopped.");
    }

    static void StartKeyTap()
    {
        callbackDelegate = KeyEventCallback;
        ulong mask = 1UL << (int)CGEventType.KeyDown;
        IntPtr tap = CGEventTapCreate(CGEventTapLocation.HIDEventTap, CGEventTapPlacement.HeadInsertEventTap, CGEventTapOptions.DefaultTap, mask, callbackDelegate, IntPtr.Zero);

        if (tap == IntPtr.Zero)
        {
            Console.WriteLine("[WARNING] Cannot create key tap. Enable Accessibility in System Settings > Privacy & Security > Accessibility.");
            return;
        }

        IntPtr source = CFMachPortCreateRunLoopSource(IntPtr.Zero, tap, 0);
        runLoop = CFRunLoopGetCurrent();
        CFRunLoopAddSource(runLoop, source, kCFRunLoopDefaultMode);
        CFRunLoopRun();
    }

    static IntPtr KeyEventCallback(IntPtr proxy, CGEventType type, IntPtr eventRef, IntPtr userInfo)
    {
        if (!monitoring) return eventRef;

        long keyCode = CGEventGetIntegerValueField(eventRef, 9);
        string keyName = GetKeyName((int)keyCode);

        if (config.StatisticsEnabled)
            WriteToReport(config.ReportPath, $"[KEY] {keyName} at {DateTime.Now:yyyy-MM-dd HH:mm:ss}");

        if (config.ModerationEnabled)
            UpdateCurrentWord((int)keyCode, keyName);

        return eventRef;
    }

    static void ProcessMonitorLoop()
    {
        List<string> runningProcesses = new List<string>();

        while (monitoring)
        {
            Process[] all = Process.GetProcesses();

            foreach (var proc in all)
            {
                string name = proc.ProcessName.ToLower();

                if (!runningProcesses.Contains(name))
                {
                    runningProcesses.Add(name);

                    if (config.StatisticsEnabled)
                        WriteToReport(config.ReportPath, $"[PROCESS] {proc.ProcessName} started at {DateTime.Now:yyyy-MM-dd HH:mm:ss}");

                    if (config.ModerationEnabled)
                    {
                        foreach (var banned in config.BannedProcesses)
                        {
                            if (name == banned.ToLower())
                            {
                                WriteToReport(config.ModerationReportPath, $"[BANNED PROCESS] {proc.ProcessName} started at {DateTime.Now:yyyy-MM-dd HH:mm:ss} - terminated");
                                try { proc.Kill(); } catch { }
                                runningProcesses.Remove(name);
                            }
                        }
                    }
                }
            }

            List<string> alive = new List<string>();
            foreach (var p in all)
                alive.Add(p.ProcessName.ToLower());

            for (int i = runningProcesses.Count - 1; i >= 0; i--)
            {
                if (!alive.Contains(runningProcesses[i]))
                    runningProcesses.RemoveAt(i);
            }

            Thread.Sleep(1000);
        }
    }

    static void UpdateCurrentWord(int keyCode, string keyName)
    {
        bool isLetter = keyName.Length == 1 && char.IsLetter(keyName[0]);
        bool isSpace = keyCode == 49;
        bool isEnter = keyCode == 36;

        if (isLetter)
        {
            currentWord += keyName.ToLower();
        }
        else if (isSpace || isEnter)
        {
            CheckWord(currentWord);
            currentWord = "";
        }
        else
        {
            currentWord = "";
        }
    }

    static void CheckWord(string word)
    {
        if (word == "") return;
        foreach (var banned in config.BannedWords)
        {
            if (word.ToLower() == banned.ToLower())
                WriteToReport(config.ModerationReportPath, $"[BANNED WORD] '{word}' typed at {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        }
    }

    static string GetKeyName(int keyCode)
    {
        switch (keyCode)
        {
            case 0: return "A";
            case 1: return "S";
            case 2: return "D";
            case 3: return "F";
            case 4: return "H";
            case 5: return "G";
            case 6: return "Z";
            case 7: return "X";
            case 8: return "C";
            case 9: return "V";
            case 11: return "B";
            case 12: return "Q";
            case 13: return "W";
            case 14: return "E";
            case 15: return "R";
            case 16: return "Y";
            case 17: return "T";
            case 18: return "1";
            case 19: return "2";
            case 20: return "3";
            case 21: return "4";
            case 22: return "6";
            case 23: return "5";
            case 25: return "9";
            case 26: return "7";
            case 28: return "8";
            case 29: return "0";
            case 31: return "O";
            case 32: return "U";
            case 34: return "I";
            case 35: return "P";
            case 37: return "L";
            case 38: return "J";
            case 40: return "K";
            case 45: return "N";
            case 46: return "M";
            case 36: return "ENTER";
            case 48: return "TAB";
            case 49: return "SPACE";
            case 51: return "BACKSPACE";
            case 53: return "ESC";
            default: return "KEY_" + keyCode;
        }
    }

    static void WriteToReport(string path, string line)
    {
        lock (fileLock)
        {
            File.AppendAllText(path, line + Environment.NewLine);
        }
    }

    static void RunReport()
    {
        Console.WriteLine("\n--- Report Viewer ---");
        Console.WriteLine("1. View statistics report");
        Console.WriteLine("2. View moderation report");
        Console.Write("Choose: ");
        string choice = Console.ReadLine();

        string path = choice == "2" ? config.ModerationReportPath : config.ReportPath;

        if (!File.Exists(path))
        {
            Console.WriteLine("Report file not found: " + path);
            return;
        }

        string[] lines = File.ReadAllLines(path);
        Console.WriteLine($"\n--- {path} ({lines.Length} lines) ---");

        int page = 0;
        int pageSize = 20;
        int totalPages = (int)Math.Ceiling(lines.Length / (double)pageSize);
        if (totalPages == 0) totalPages = 1;

        while (true)
        {
            int start = page * pageSize;
            int end = Math.Min(start + pageSize, lines.Length);

            for (int i = start; i < end; i++)
                Console.WriteLine(lines[i]);

            Console.Write($"\nPage {page + 1}/{totalPages}. [n]ext, [p]rev, [q]uit: ");
            string input = Console.ReadLine();

            if (input == "q") break;
            else if (input == "n" && page < totalPages - 1) page++;
            else if (input == "p" && page > 0) page--;
        }
    }
}