using System;
using System.Collections;
using System.Collections.Generic;
using System.ComponentModel;
using System.ComponentModel.Composition;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using Mendix.StudioPro.ExtensionsAPI.UI.Menu;
using Mendix.StudioPro.ExtensionsAPI.UI.Services;

namespace MxTwoWaySqlExtension;

[Export(typeof(MenuExtension))]
public class OpenSqlFileMenuExtension : MenuExtension, IDisposable
{
    private readonly IDockingWindowService _dockingWindowService;
    private Thread? _hookThread;
    private volatile bool _isRunning = true;
    private IntPtr _hookId = IntPtr.Zero;
    private HookProc? _hookProc; // GC回収防止用参照保持

    private static readonly (string ParamKey, string? SubDir)[] SupportedActions = new[]
    {
        ("twowaysqlfilename", Path.Combine("resources", "sql")),
        ("saferoqlfilename", Path.Combine("resources", "saferoql")),
        ("templatefilepath", "resources"),
        ("excelfilepath", null)
    };

    // --- Win32 API 定義 ---
    [DllImport("user32.dll", EntryPoint = "MessageBoxW", CharSet = CharSet.Unicode)]
    private static extern int Win32MessageBox(IntPtr hWnd, string text, string caption, uint type);

    private delegate IntPtr HookProc(int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(int idHook, HookProc lpfn, IntPtr hMod, uint dwThreadId);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnhookWindowsHookEx(IntPtr hhk);

    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    private static extern IntPtr GetModuleHandle(string? lpModuleName);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    [DllImport("user32.dll")]
    private static extern int GetMessage(out MSG lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax);

    [DllImport("user32.dll")]
    private static extern bool TranslateMessage([In] ref MSG lpMsg);

    [DllImport("user32.dll")]
    private static extern IntPtr DispatchMessage([In] ref MSG lpMsg);

    [DllImport("user32.dll")]
    private static extern bool PostThreadMessage(uint idThread, uint Msg, IntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int x;
        public int y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSG
    {
        public IntPtr hwnd;
        public uint message;
        public IntPtr wParam;
        public IntPtr lParam;
        public uint time;
        public POINT pt;
    }

    private const int WH_KEYBOARD_LL = 13;
    private const int WM_KEYDOWN = 0x0100;
    private const int WM_SYSKEYDOWN = 0x0104;
    private const uint WM_QUIT = 0x0012;

    private const int VK_SHIFT = 0x10;
    private const int VK_CONTROL = 0x11;
    private const int VK_J = 0x4A; // Ctrl+Shift+J: バインド変数チェック
    private const int VK_K = 0x4B; // Ctrl+Shift+K: 外部エディタで開く

    private const uint MB_OK = 0x00000000;
    private const uint MB_YESNO = 0x00000004;
    private const uint MB_ICONERROR = 0x00000010;
    private const uint MB_ICONQUESTION = 0x00000020;
    private const uint MB_ICONWARNING = 0x00000030;
    private const uint MB_ICONINFORMATION = 0x00000040;
    private const uint MB_TOPMOST = 0x00040000;
    private const uint MB_SETFOREGROUND = 0x00010000;

    private const int IDYES = 6;
    private const int IDNO = 7;

    private uint _hookThreadId;

    [ImportingConstructor]
    public OpenSqlFileMenuExtension(IDockingWindowService dockingWindowService)
    {
        _dockingWindowService = dockingWindowService;
        StartHookListener();
    }

    private void StartHookListener()
    {
        _hookThread = new Thread(() =>
        {
            _hookThreadId = GetCurrentThreadId();
            _hookProc = HookCallback;

            using var curProcess = Process.GetCurrentProcess();
            using var curModule = curProcess.MainModule;
            var modHandle = GetModuleHandle(curModule?.ModuleName);

            _hookId = SetWindowsHookEx(WH_KEYBOARD_LL, _hookProc, modHandle, 0);

            while (_isRunning && GetMessage(out MSG msg, IntPtr.Zero, 0, 0) > 0)
            {
                TranslateMessage(ref msg);
                DispatchMessage(ref msg);
            }

            if (_hookId != IntPtr.Zero)
            {
                UnhookWindowsHookEx(_hookId);
            }
        })
        {
            IsBackground = true
        };
        _hookThread.Start();
    }

    private IntPtr HookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0 && (wParam == (IntPtr)WM_KEYDOWN || wParam == (IntPtr)WM_SYSKEYDOWN))
        {
            int vkCode = Marshal.ReadInt32(lParam);

            if (vkCode == VK_K || vkCode == VK_J)
            {
                bool isCtrlDown = (GetAsyncKeyState(VK_CONTROL) & 0x8000) != 0;
                bool isShiftDown = (GetAsyncKeyState(VK_SHIFT) & 0x8000) != 0;

                if (isCtrlDown && isShiftDown)
                {
                    // 最前面のウィンドウがこの Studio Pro インスタンスか判定
                    var fgWnd = GetForegroundWindow();
                    GetWindowThreadProcessId(fgWnd, out uint fgPid);

                    if (fgPid == (uint)Process.GetCurrentProcess().Id)
                    {
                        if (vkCode == VK_K)
                        {
                            ThreadPool.QueueUserWorkItem(_ => Execute());
                        }
                        else
                        {
                            ThreadPool.QueueUserWorkItem(_ => ExecuteBindCheck());
                        }
                        return (IntPtr)1; // 入力を消費して他への伝搬を抑止
                    }
                }
            }
        }

        return CallNextHookEx(_hookId, nCode, wParam, lParam);
    }

    public override IEnumerable<MenuViewModel> GetMenus()
    {
        yield return new MenuViewModel(
            "Open SQL/OQL/jXLS File in External Editor (Ctrl+Shift+K)",
            Execute
        );
        yield return new MenuViewModel(
            "Check TwoWaySQL Bind Variables (Ctrl+Shift+J)",
            ExecuteBindCheck
        );
    }

    private void Execute()
    {
        try
        {
            if (!TryResolveTargetAction(onlyTwoWaySql: false, out var projectDir, out _, out _, out var targetInfo))
            {
                return;
            }

            // パスの正規化および解決
            var cleanRelativePath = targetInfo.RawPath.Trim('\'', '"', ' ', '\r', '\n');
            string fullPath;

            if (targetInfo.SubDir == null)
            {
                // excelFilePath 用：Java の convertPath 相当の変数展開を実施
                var mxdbunitEnv = Environment.GetEnvironmentVariable("MXDBUNIT") ?? "";
                var homeDir = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) ?? "";
                var resourcesPath = Path.Combine(projectDir, "resources");

                var converted = cleanRelativePath.Replace("\\", "/")
                                                 .Replace("$MXDBUNIT", mxdbunitEnv)
                                                 .Replace("$HOME", homeDir)
                                                 .Replace("$RESOURCES", resourcesPath)
                                                 .Replace('/', Path.DirectorySeparatorChar);

                fullPath = Path.IsPathRooted(converted)
                    ? Path.GetFullPath(converted)
                    : Path.Combine(projectDir, converted);
            }
            else
            {
                // TwoWaySQL / SaferOQL / jXLS 用：指定の SubDir 配下で解決
                var normalized = cleanRelativePath.Replace('/', Path.DirectorySeparatorChar)
                                                  .Replace('\\', Path.DirectorySeparatorChar);
                fullPath = Path.Combine(projectDir, targetInfo.SubDir, normalized);
            }

            var targetDir = Path.GetDirectoryName(fullPath) ?? projectDir;

            // ファイルおよび配置先フォルダの存在チェック
            if (!File.Exists(fullPath))
            {
                if (!Directory.Exists(targetDir))
                {
                    var notFoundMessage = $"The specified file does not exist, and target folder was not found:\n{targetDir}\n\nOperation aborted.";
                    ShowDialog(notFoundMessage, MB_OK | MB_ICONWARNING);
                    return;
                }

                var message = $"File not found:\n{cleanRelativePath}\n\nWould you like to open the target folder in File Explorer?\n({targetDir})";
                int result = ShowDialog(message, MB_YESNO | MB_ICONQUESTION);

                if (result == IDYES)
                {
                    Process.Start(new ProcessStartInfo
                    {
                        FileName = "explorer.exe",
                        Arguments = $"\"{targetDir}\"",
                        UseShellExecute = true
                    });
                }

                return;
            }

            OpenFileWithDefaultApp(fullPath);
        }
        catch (Exception ex)
        {
            ShowDialog($"An error occurred:\n{ex.Message}", MB_ICONERROR);
        }
    }

    private void ExecuteBindCheck()
    {
        try
        {
            if (!TryResolveTargetAction(onlyTwoWaySql: true, out var projectDir, out var microflow, out var actionObj, out var targetInfo))
            {
                return;
            }

            var cleanRelativePath = targetInfo.RawPath.Trim('\'', '"', ' ', '\r', '\n');
            var normalized = cleanRelativePath.Replace('/', Path.DirectorySeparatorChar)
                                              .Replace('\\', Path.DirectorySeparatorChar);
            var fullSqlPath = Path.Combine(projectDir, "resources", "sql", normalized);

            if (!File.Exists(fullSqlPath))
            {
                ShowDialog($"SQL file not found:\n{fullSqlPath}", MB_ICONWARNING);
                return;
            }

            var sqlContent = File.ReadAllText(fullSqlPath, Encoding.UTF8);
            var sqlVars = ExtractPmbVariablesFromSql(sqlContent);
            var mfParams = CollectTwoWaySqlParameters(microflow, actionObj);

            // SQLにあるがMicroflow側にない
            var missingInMf = sqlVars.Where(v => !mfParams.AvailableNames.Contains(v)).OrderBy(v => v).ToList();
            // Microflow側にあるがSQLに使われていない
            var unusedInSql = mfParams.AvailableNames.Where(v => !sqlVars.Contains(v)).OrderBy(v => v).ToList();

            var sb = new StringBuilder();
            sb.AppendLine($"Target SQL: {normalized}");
            if (mfParams.ResolvedEntities.Count > 0)
            {
                sb.AppendLine($"Parameter Entity: {string.Join(", ", mfParams.ResolvedEntities)}");
            }
            sb.AppendLine();

            if (missingInMf.Count == 0)
            {
                sb.AppendLine("OK(^_^): All bind variables in SQL are provided in Microflow.");
            }
            else
            {
                sb.AppendLine($"[MISSING in Microflow] ({missingInMf.Count}):");
                foreach (var v in missingInMf)
                {
                    sb.AppendLine($"  - pmb.{v}");
                }
            }

            // エンティティ一括渡しがない場合のみ未使用パラメータを表示
            if (unusedInSql.Count > 0 && mfParams.ResolvedEntities.Count == 0)
            {
                sb.AppendLine();
                sb.AppendLine($"[Unused in SQL] ({unusedInSql.Count}):");
                foreach (var v in unusedInSql)
                {
                    sb.AppendLine($"  - {v}");
                }
            }

            if (mfParams.DynamicOrUnresolvedNotes.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine("[Notes]:");
                foreach (var note in mfParams.DynamicOrUnresolvedNotes)
                {
                    sb.AppendLine($"  - {note}");
                }
            }

            var icon = missingInMf.Count > 0 ? MB_ICONWARNING : MB_ICONINFORMATION;
            ShowDialog(sb.ToString(), icon);
        }
        catch (Exception ex)
        {
            ShowDialog($"An error occurred during bind check:\n{ex.Message}", MB_ICONERROR);
        }
    }

    private bool TryResolveTargetAction(
        bool onlyTwoWaySql,
        out string projectDir,
        out object microflow,
        out object actionObj,
        out (string RawPath, string? SubDir) targetInfo)
    {
        projectDir = string.Empty;
        microflow = null!;
        actionObj = null!;
        targetInfo = default;

        var dockType = _dockingWindowService.GetType();

        // 1. プロジェクトルートの取得（v11 / v10.24 両対応）
        var projectManagerField = dockType.GetField("<projectManager>P", BindingFlags.NonPublic | BindingFlags.Instance)
                               ?? Array.Find(dockType.GetFields(BindingFlags.NonPublic | BindingFlags.Instance),
                                             f => f.Name.IndexOf("projectManager", StringComparison.OrdinalIgnoreCase) >= 0);
        var projectManager = projectManagerField?.GetValue(_dockingWindowService);
        var project = projectManager?.GetType().GetProperty("Project")?.GetValue(projectManager);
        projectDir = project?.GetType().GetProperty("ProjectDir")?.GetValue(project)?.ToString() ?? string.Empty;

        if (string.IsNullOrEmpty(projectDir))
        {
            ShowDialog("Failed to retrieve the project directory.", MB_ICONERROR);
            return false;
        }

        // 2. アクティブなエディタ・タブの取得（v11 / v10.24 両対応）
        var docEditorManagerField = dockType.GetField("<documentEditorManager>P", BindingFlags.NonPublic | BindingFlags.Instance)
                                 ?? Array.Find(dockType.GetFields(BindingFlags.NonPublic | BindingFlags.Instance),
                                               f => f.Name.IndexOf("documentEditorManager", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                                    f.Name.IndexOf("tabbedEditorManager", StringComparison.OrdinalIgnoreCase) >= 0);
        var docEditorManager = docEditorManagerField?.GetValue(_dockingWindowService);

        if (docEditorManager == null)
        {
            ShowDialog("No document editor manager found.", MB_ICONWARNING);
            return false;
        }

        var managerType = docEditorManager.GetType();
        var activeTabField = managerType.GetField("activeTab", BindingFlags.NonPublic | BindingFlags.Instance);
        var activeTab = activeTabField?.GetValue(docEditorManager)
                     ?? managerType.GetProperty("ActiveEditor", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)?.GetValue(docEditorManager);

        var getActiveDocMethod = managerType.GetMethod("GetActiveDocument", BindingFlags.Public | BindingFlags.Instance);
        var activeDoc = getActiveDocMethod?.Invoke(docEditorManager, null)
                     ?? activeTab?.GetType().GetProperty("Document", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)?.GetValue(activeTab);

        if (activeDoc == null)
        {
            ShowDialog("No active editor found. Please open a Microflow tab.", MB_ICONWARNING);
            return false;
        }

        microflow = activeDoc;

        // 3. 選択要素の判定（明示的に選択されている場合は Disabled でも対象とする）
        var selectedObjects = GetSelectedObjectsFromActiveTab(activeTab);
        if (selectedObjects.Count > 0)
        {
            foreach (var sel in selectedObjects)
            {
                var info = ExtractFileInfoFromObject(sel, onlyTwoWaySql);
                if (info != null)
                {
                    actionObj = sel;
                    targetInfo = info.Value;
                    return true;
                }
            }
        }

        // 4. 選択要素に対象アクションがない場合、Microflow 全体を走査（Disabled なアクションは除外）
        var allMatches = FindAllMatchingActionsInMicroflow(activeDoc, onlyTwoWaySql);

        if (allMatches.Count == 0)
        {
            var msg = onlyTwoWaySql
                ? "No enabled TwoWaySQL action found in the current Microflow."
                : "No enabled TwoWaySQL, SaferOQL, or jXLS action found in the current Microflow.";
            ShowDialog(msg, MB_ICONINFORMATION);
            return false;
        }

        if (allMatches.Count > 1)
        {
            ShowDialog($"Multiple ({allMatches.Count}) query actions found in this Microflow.\nPlease select the specific action on the canvas.", MB_ICONWARNING);
            return false;
        }

        actionObj = allMatches[0].ActionObj;
        targetInfo = allMatches[0].Info;
        return true;
    }

    private static bool IsActivityDisabled(object? activityObj)
    {
        if (activityObj == null) return false;
        var disabledProp = activityObj.GetType().GetProperty("Disabled", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        if (disabledProp?.GetValue(activityObj) is bool isDisabled)
        {
            return isDisabled;
        }
        return false;
    }

    private static int ShowDialog(string message, uint flags)
    {
        var ownerHwnd = GetForegroundWindow();
        return Win32MessageBox(ownerHwnd, message, "TwoWaySQL Extension", flags | MB_SETFOREGROUND | MB_TOPMOST);
    }

    private static List<object> GetSelectedObjectsFromActiveTab(object? activeTab)
    {
        var result = new List<object>();
        if (activeTab == null) return result;

        var editorProp = activeTab.GetType().GetProperty("Editor", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        var editor = editorProp?.GetValue(activeTab) ?? activeTab;
        if (editor == null) return result;

        var editorType = editor.GetType();
        var selectionProp = editorType.GetProperty("Selection", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        var selection = selectionProp?.GetValue(editor);

        if (selection != null)
        {
            var objectsProp = selection.GetType().GetProperty("Objects", BindingFlags.Public | BindingFlags.Instance);
            if (objectsProp?.GetValue(selection) is IEnumerable objects)
            {
                foreach (var item in objects)
                {
                    if (item != null)
                    {
                        result.Add(item);
                    }
                }
            }
        }

        return result;
    }

    private static List<(object ActionObj, (string RawPath, string? SubDir) Info)> FindAllMatchingActionsInMicroflow(object microflow, bool onlyTwoWaySql)
    {
        var matches = new List<(object ActionObj, (string RawPath, string? SubDir) Info)>();

        var objCollectionProp = microflow.GetType().GetProperty("ObjectCollection", BindingFlags.Public | BindingFlags.Instance);
        var objCollection = objCollectionProp?.GetValue(microflow);
        if (objCollection == null) return matches;

        var objectsProp = objCollection.GetType().GetProperty("Objects", BindingFlags.Public | BindingFlags.Instance);
        var objects = objectsProp?.GetValue(objCollection) as IEnumerable;
        if (objects == null) return matches;

        foreach (var mfObj in objects)
        {
            if (mfObj == null) continue;
            // Disabled なアクションは自動走査の対象外にする
            if (IsActivityDisabled(mfObj)) continue;

            var info = ExtractFileInfoFromObject(mfObj, onlyTwoWaySql);
            if (info != null)
            {
                matches.Add((mfObj, info.Value));
            }
        }

        return matches;
    }

    private static (string RawPath, string? SubDir)? ExtractFileInfoFromObject(object targetObj, bool onlyTwoWaySql)
    {
        if (targetObj == null) return null;

        var actionProp = targetObj.GetType().GetProperty("Action", BindingFlags.Public | BindingFlags.Instance);
        var action = actionProp?.GetValue(targetObj) ?? targetObj;

        var mappingsProp = action.GetType().GetProperty("ParameterMappings", BindingFlags.Public | BindingFlags.Instance);
        var mappings = mappingsProp?.GetValue(action) as IEnumerable;
        if (mappings == null) return null;

        foreach (var mapping in mappings)
        {
            if (mapping == null) continue;

            var paramName = mapping.GetType().GetProperty("Parameter")?.GetValue(mapping)?.ToString() ?? "";
            var paramId = mapping.GetType().GetProperty("ParameterId")?.GetValue(mapping)?.ToString() ?? "";

            foreach (var (targetParamKey, subDir) in SupportedActions)
            {
                if (onlyTwoWaySql && targetParamKey != "twowaysqlfilename") continue;

                bool isMatched = paramName.IndexOf(targetParamKey, StringComparison.OrdinalIgnoreCase) >= 0 ||
                                 paramId.IndexOf(targetParamKey, StringComparison.OrdinalIgnoreCase) >= 0;

                if (isMatched)
                {
                    var exprText = ExtractMappingExpressionText(mapping);
                    if (!string.IsNullOrEmpty(exprText))
                    {
                        return (exprText, subDir);
                    }
                }
            }
        }

        return null;
    }

    private static string? ExtractMappingExpressionText(object mapping)
    {
        var valObj = mapping.GetType().GetProperty("Value", BindingFlags.Public | BindingFlags.Instance)?.GetValue(mapping);
        if (valObj == null) return null;

        var argObj = valObj.GetType().GetProperty("Argument", BindingFlags.Public | BindingFlags.Instance)?.GetValue(valObj);
        if (argObj != null)
        {
            return argObj.GetType().GetProperty("Expr", BindingFlags.Public | BindingFlags.Instance)?.GetValue(argObj)?.ToString()
                ?? argObj.ToString();
        }
        return null;
    }

    // =========================================================================
    // TwoWaySQL バインド変数チェック用ロジック
    // =========================================================================

    private sealed class CollectedParameters
    {
        public HashSet<string> AvailableNames { get; } = new(StringComparer.OrdinalIgnoreCase);
        public List<string> ResolvedEntities { get; } = new();
        public List<string> DynamicOrUnresolvedNotes { get; } = new();
    }

    private static HashSet<string> ExtractPmbVariablesFromSql(string sqlContent)
    {
        var vars = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // 1. /*pmb.VarName*/ 形式のバインド変数コメント
        var bindRegex = new Regex(@"/\*\s*pmb\.([a-zA-Z_][a-zA-Z0-9_]*)\s*\*/", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        foreach (Match m in bindRegex.Matches(sqlContent))
        {
            vars.Add(m.Groups[1].Value);
        }

        // 2. /*IF ...*/ / /*ELIF ...*/ 内の pmb.VarName
        var ifRegex = new Regex(@"/\*\s*(?:IF|ELIF)\s+(.*?)\*/", RegexOptions.Compiled | RegexOptions.Singleline | RegexOptions.IgnoreCase);
        var pmbInExprRegex = new Regex(@"\bpmb\.([a-zA-Z_][a-zA-Z0-9_]*)\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);

        foreach (Match m in ifRegex.Matches(sqlContent))
        {
            var expr = Regex.Replace(m.Groups[1].Value, @"'[^']*'", " ");
            foreach (Match pmbMatch in pmbInExprRegex.Matches(expr))
            {
                vars.Add(pmbMatch.Groups[1].Value);
            }
        }

        // 3. /*FOR item : pmb.ListVar */ 形式のループ変数
        var forRegex = new Regex(@"/\*\s*FOR\s+[a-zA-Z_][a-zA-Z0-9_]*\s*:\s*pmb\.([a-zA-Z_][a-zA-Z0-9_]*)\s*\*/", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        foreach (Match m in forRegex.Matches(sqlContent))
        {
            vars.Add(m.Groups[1].Value);
        }

        return vars;
    }

    private static CollectedParameters CollectTwoWaySqlParameters(object microflow, object targetActionActivity)
    {
        var result = new CollectedParameters();
        var mfType = microflow.GetType();

        // SequenceFlow の逆引きマップ (Destination -> List<Origin>)
        var incomingMap = new Dictionary<object, List<object>>();
        if (mfType.GetProperty("Flows", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)?.GetValue(microflow) is IEnumerable flows)
        {
            foreach (var flow in flows)
            {
                if (flow == null) continue;
                var origin = flow.GetType().GetProperty("Origin")?.GetValue(flow);
                var dest = flow.GetType().GetProperty("Destination")?.GetValue(flow);
                if (origin != null && dest != null)
                {
                    if (!incomingMap.TryGetValue(dest, out var list))
                    {
                        list = new List<object>();
                        incomingMap[dest] = list;
                    }
                    list.Add(origin);
                }
            }
        }

        // ターゲット実行アクション自身の Parameter 引数（エンティティ直接渡し）を検査
        InspectActionForParameters(microflow, targetActionActivity, targetActionActivity, result, isTargetAction: true);

        // 直前から StartEvent または前の TwoWaySQL 実行アクションまで逆順探索
        var queue = new Queue<object>();
        var visited = new HashSet<object> { targetActionActivity };

        if (incomingMap.TryGetValue(targetActionActivity, out var initialOrigins))
        {
            foreach (var o in initialOrigins)
            {
                if (visited.Add(o)) queue.Enqueue(o);
            }
        }

        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            var typeName = current.GetType().Name;

            if (typeName == "StartEvent") continue;

            if (typeName == "ActionActivity")
            {
                // Disabled なアクションはパラメータ設定も実行もスキップされるため無視
                if (!IsActivityDisabled(current))
                {
                    var javaActionId = GetJavaActionName(current);
                    if (!string.IsNullOrEmpty(javaActionId))
                    {
                        // 前の TwoWaySQL 実行アクション（有効なもの）に当たったらこの経路は終了
                        if (IsTwoWaySqlExecutionAction(javaActionId)) continue;

                        InspectActionForParameters(microflow, targetActionActivity, current, result, isTargetAction: false);
                    }
                }
            }

            if (incomingMap.TryGetValue(current, out var upstream))
            {
                foreach (var up in upstream)
                {
                    if (visited.Add(up)) queue.Enqueue(up);
                }
            }
        }

        return result;
    }

    private static string? GetJavaActionName(object actionActivity)
    {
        var action = actionActivity.GetType().GetProperty("Action")?.GetValue(actionActivity);
        return action?.GetType().GetProperty("JavaActionId")?.GetValue(action)?.ToString();
    }

    private static bool IsTwoWaySqlExecutionAction(string javaActionId)
    {
        return javaActionId.StartsWith("TwoWaySQL.", StringComparison.OrdinalIgnoreCase)
            && javaActionId.Contains("ByTwoWaySql", StringComparison.OrdinalIgnoreCase);
    }

    private static void InspectActionForParameters(
        object microflow,
        object targetActionActivity,
        object actionActivity,
        CollectedParameters result,
        bool isTargetAction)
    {
        var action = actionActivity.GetType().GetProperty("Action")?.GetValue(actionActivity);
        if (action == null) return;

        var javaActionId = action.GetType().GetProperty("JavaActionId")?.GetValue(action)?.ToString() ?? "";
        var mappings = action.GetType().GetProperty("ParameterMappings")?.GetValue(action) as IEnumerable;
        if (mappings == null) return;

        // 1. 実行アクション自身の Parameter 引数
        if (isTargetAction)
        {
            foreach (var m in mappings)
            {
                if (m == null) continue;
                var paramId = m.GetType().GetProperty("ParameterId")?.GetValue(m)?.ToString() ?? "";
                if (paramId.EndsWith(".Parameter", StringComparison.OrdinalIgnoreCase))
                {
                    var expr = ExtractMappingExpressionText(m)?.Trim();
                    if (!string.IsNullOrEmpty(expr) && !expr.Equals("empty", StringComparison.OrdinalIgnoreCase))
                    {
                        ResolveEntityAttributesFromVarExpr(microflow, targetActionActivity, expr, result);
                    }
                }
            }
            return;
        }

        // 2. AddParametersFromEntity アクション
        if (javaActionId.Equals("TwoWaySQL.AddParametersFromEntity", StringComparison.OrdinalIgnoreCase))
        {
            foreach (var m in mappings)
            {
                if (m == null) continue;
                var expr = ExtractMappingExpressionText(m)?.Trim();
                if (!string.IsNullOrEmpty(expr) && expr.StartsWith("$"))
                {
                    ResolveEntityAttributesFromVarExpr(microflow, targetActionActivity, expr, result);
                }
            }
            return;
        }

        // 3. AddBooleanParameter / AddStringParameter / AddListParameter 等（6種）
        if (javaActionId.StartsWith("TwoWaySQL.Add", StringComparison.OrdinalIgnoreCase)
            && javaActionId.EndsWith("Parameter", StringComparison.OrdinalIgnoreCase))
        {
            foreach (var m in mappings)
            {
                if (m == null) continue;
                var paramId = m.GetType().GetProperty("ParameterId")?.GetValue(m)?.ToString() ?? "";
                if (paramId.EndsWith(".name", StringComparison.OrdinalIgnoreCase))
                {
                    var expr = ExtractMappingExpressionText(m)?.Trim();
                    if (!string.IsNullOrEmpty(expr))
                    {
                        if (expr.StartsWith("'") && expr.EndsWith("'") && expr.Length >= 2)
                        {
                            result.AvailableNames.Add(expr.Substring(1, expr.Length - 2));
                        }
                        else
                        {
                            result.DynamicOrUnresolvedNotes.Add($"Dynamic param name: {expr}");
                        }
                    }
                }
            }
        }
    }

    private static object? ResolveEntityFromDataType(object? dataType, object context)
    {
        if (dataType == null) return null;

        var typeStr = dataType.ToString()?.Trim();
        if (string.IsNullOrEmpty(typeStr)) return null;
        if (typeStr.StartsWith("List ", StringComparison.OrdinalIgnoreCase)) return null;

        var parts = typeStr.Split('.');
        if (parts.Length != 2) return null;

        var targetModuleName = parts[0];
        var targetEntityName = parts[1];

        // 1. まず microflow 自身の所属モジュールを優先チェック（同一モジュールなら全モジュール走査をスキップ）
        var getModuleMethod = context.GetType()
            .GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
            .FirstOrDefault(m => m.Name == "GetModule" && m.GetParameters().Length == 0);
        var ownModule = getModuleMethod?.Invoke(context, null);
        if (ownModule != null)
        {
            var foundInOwn = FindEntityInModule(ownModule, targetModuleName, targetEntityName);
            if (foundInOwn != null) return foundInOwn;
        }

        // 2. 別モジュールのエンティティの場合のみ GetRuntimeModules() で全モジュールを走査
        var getProjectMethod = context.GetType()
            .GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
            .FirstOrDefault(m => m.Name == "GetProject" && m.GetParameters().Length == 0);
        var project = getProjectMethod?.Invoke(context, null)
                   ?? context.GetType().GetProperty("Project", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)?.GetValue(context);
        if (project == null) return null;

        var getRuntimeModulesMethod = project.GetType()
            .GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
            .FirstOrDefault(m => m.Name == "GetRuntimeModules" && m.GetParameters().Length == 0);
        var modules = getRuntimeModulesMethod?.Invoke(project, null) as IEnumerable
                   ?? project.GetType().GetProperty("Modules", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)?.GetValue(project) as IEnumerable;
        if (modules == null) return null;

        foreach (var mod in modules)
        {
            if (mod == null) continue;
            var found = FindEntityInModule(mod, targetModuleName, targetEntityName);
            if (found != null) return found;
        }

        return null;
    }

    private static object? FindEntityInModule(object module, string targetModuleName, string targetEntityName)
    {
        var modName = module.GetType().GetProperty("Name", BindingFlags.Public | BindingFlags.Instance)?.GetValue(module)?.ToString();
        if (!string.Equals(modName, targetModuleName, StringComparison.OrdinalIgnoreCase)) return null;

        var domainModel = module.GetType().GetProperty("DomainModel", BindingFlags.Public | BindingFlags.Instance)?.GetValue(module);
        var entities = domainModel?.GetType().GetProperty("Entities", BindingFlags.Public | BindingFlags.Instance)?.GetValue(domainModel) as IEnumerable;
        if (entities == null) return null;

        foreach (var ent in entities)
        {
            if (ent == null) continue;
            var entName = ent.GetType().GetProperty("Name", BindingFlags.Public | BindingFlags.Instance)?.GetValue(ent)?.ToString();
            if (string.Equals(entName, targetEntityName, StringComparison.OrdinalIgnoreCase))
            {
                return ent;
            }
        }

        return null;
    }

    private static void ResolveEntityAttributesFromVarExpr(
        object microflow,
        object targetActionActivity,
        string expr,
        CollectedParameters result)
    {
        var varName = expr.TrimStart('$');
        object? dataType = null;

        // 対象変数1つだけを ScopeVariables からピンポイント検索
        var scopeVars = targetActionActivity.GetType().GetProperty("ScopeVariables", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
                                            ?.GetValue(targetActionActivity) as IEnumerable;
        if (scopeVars != null)
        {
            foreach (var v in scopeVars)
            {
                if (v == null) continue;
                var vType = v.GetType();
                var name = vType.GetProperty("Name")?.GetValue(v)?.ToString();
                if (string.Equals(name, varName, StringComparison.OrdinalIgnoreCase))
                {
                    dataType = vType.GetProperty("DataType")?.GetValue(v);
                    break;
                }
            }
        }

        var entity = ResolveEntityFromDataType(dataType, microflow);
        if (entity != null)
        {
            var entityName = entity.GetType().GetProperty("Name")?.GetValue(entity)?.ToString() ?? varName;
            result.ResolvedEntities.Add($"{expr} ({entityName})");

            CollectEntityAttributesIncludingAncestors(entity, result.AvailableNames);
        }
        else
        {
            result.DynamicOrUnresolvedNotes.Add($"Entity variable unresolved: {expr}");
        }
    }

    private static void CollectEntityAttributesIncludingAncestors(object entity, HashSet<string> availableNames)
    {
        var visitedEntities = new HashSet<object>();
        object? current = entity;

        while (current != null && visitedEntities.Add(current))
        {
            var currType = current.GetType();

            // 1. GetAttributes(includeSystem: false, includeGeneralization: true) があれば優先利用
            var getAttrs2Bool = currType
                .GetMethods(BindingFlags.Public | BindingFlags.Instance)
                .FirstOrDefault(m =>
                {
                    if (m.Name != "GetAttributes") return false;
                    var p = m.GetParameters();
                    return p.Length == 2 && p[0].ParameterType == typeof(bool) && p[1].ParameterType == typeof(bool);
                });

            IEnumerable? attrs = null;
            if (getAttrs2Bool != null)
            {
                attrs = getAttrs2Bool.Invoke(current, new object[] { false, true }) as IEnumerable;
            }
            else
            {
                var getAttrs0 = currType
                    .GetMethods(BindingFlags.Public | BindingFlags.Instance)
                    .FirstOrDefault(m => m.Name == "GetAttributes" && m.GetParameters().Length == 0);
                attrs = currType.GetProperty("Attributes")?.GetValue(current) as IEnumerable
                     ?? getAttrs0?.Invoke(current, null) as IEnumerable;
            }

            if (attrs != null)
            {
                foreach (var attr in attrs)
                {
                    var attrName = attr?.GetType().GetProperty("Name")?.GetValue(attr)?.ToString();
                    if (!string.IsNullOrEmpty(attrName))
                    {
                        availableNames.Add(attrName);
                    }
                }
            }

            // 2. Generalization（親エンティティ）を遡る
            var genProp = currType.GetProperty("Generalization", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            current = genProp?.GetValue(current);
        }
    }

    private static void OpenFileWithDefaultApp(string filePath)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = filePath,
                UseShellExecute = true
            };
            Process.Start(psi);
        }
        catch (Win32Exception)
        {
            var psi = new ProcessStartInfo
            {
                FileName = "rundll32.exe",
                Arguments = $"shell32.dll,OpenAs_RunDLL \"{filePath}\"",
                UseShellExecute = true
            };
            Process.Start(psi);
        }
    }

    public void Dispose()
    {
        _isRunning = false;
        if (_hookThreadId != 0)
        {
            PostThreadMessage(_hookThreadId, WM_QUIT, IntPtr.Zero, IntPtr.Zero);
        }
    }
}