function Read-DesktopText($Parent, [string]$Id) {
    (Find-Element $Parent $Id).GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).Current.Value
}
function Set-DesktopText($Parent, [string]$Id, [string]$Value) {
    $element = Wait-For "enabled $Id" {
        $entry = Find-Element $Parent $Id
        if ($entry -and $entry.Current.IsEnabled) { $entry }
    }
    $element.GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).SetValue($Value)
}
function Select-DesktopTab($Parent, [string]$Id) {
    $element = Wait-For "enabled $Id" {
        $entry = Find-Element $Parent $Id
        if ($entry -and $entry.Current.IsEnabled) { $entry }
    }
    try { $element.GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select() }
    catch { throw "Could not select $Id. $($_.Exception.Message)" }
}
function Get-DesktopPanel([string]$Id, $DesktopProcess) {
    Wait-For $Id {
        Find-DesktopPanel $Id $DesktopProcess.Id
    }
}
function Find-DesktopPanel([string]$Id, [int]$ProcessId) {
    $automation = [Windows.Automation.AutomationElement]
    $condition = [Windows.Automation.AndCondition]::new(
        [Windows.Automation.PropertyCondition]::new($automation::AutomationIdProperty, $Id),
        [Windows.Automation.PropertyCondition]::new($automation::ProcessIdProperty, $ProcessId))
    $automation::RootElement.FindFirst([Windows.Automation.TreeScope]::Descendants, $condition)
}
function Wait-DesktopLabel($Parent, [string]$Id, [string]$Text) {
    [void](Wait-For "$Id matching $Text" {
        $element = Find-Element $Parent $Id
        if ($element -and $element.Current.Name -like "*$Text*") { $element }
    } 16)
}
function Confirm-DesktopPrompt([string]$Title, $DesktopProcess) {
    $dialog = Get-DesktopPanel 'ToolConfirmation' $DesktopProcess
    if ($dialog.Current.Name -ne $Title) { throw "Unexpected confirmation window: $($dialog.Current.Name)" }
    Invoke-Button $dialog 'ConfirmToolAction'
}
function Close-DesktopPanel($Panel, [string]$PanelId, [string]$CloseId) {
    $ownerProcessId = $Panel.Current.ProcessId
    Invoke-Button $Panel $CloseId
    [void](Wait-For "$PanelId closed" {
        if (-not (Find-DesktopPanel $PanelId $ownerProcessId)) { $true }
    })
}
function Test-DesktopLifecycle {
    $addr = 'http://127.0.0.1:' + $port
    Set-Content -LiteralPath (Join-Path $coldData 'verified_version.py') -Value '# Local regression version marker' -Encoding ascii
    Invoke-Button $window 'OpenManagement'
    $manager = Get-DesktopPanel 'ManagementWindow' $fresh
    Wait-DesktopLabel $manager 'ManagementStatus' '已读取'
    Select-DesktopTab $manager 'RuntimeTab'
    Wait-DesktopLabel $manager 'RuntimeSummary' '有本地新版本'
    Invoke-Button $manager 'UpdateBackend'
    Confirm-DesktopPrompt '更新后台' $fresh
    $updated = Wait-For 'verified replacement backend' {
        try {
            $state = Read-Backend ($addr + '/api/runtime')
            if ($state.pid -ne $coldRuntime.pid -and -not $state.needs_update -and $state.instance_id -eq $expectedInstance) { $state }
        } catch { }
    } 22
    $script:ownedBackend = Get-Process -Id $updated.pid
    Wait-DesktopLabel $manager 'ManagementStatus' '已更新并重新连接'
    Invoke-Button $manager 'StopBackend'
    Confirm-DesktopPrompt '停止后台' $fresh
    Wait-DesktopLabel $manager 'ManagementStatus' '后台已停止'
    if (-not $script:ownedBackend.WaitForExit(5000)) { throw 'Explicit stop did not stop the owned idle backend' }
    Invoke-Button $manager 'StartBackend'
    $resumed = Wait-For 'idle local backend resumes' {
        try {
            $state = Read-Backend ($addr + '/api/runtime')
            if ($state.pid -ne $updated.pid -and $state.instance_id -eq $expectedInstance) { $state }
        } catch { }
    } 22
    $script:ownedBackend = Get-Process -Id $resumed.pid
    Wait-DesktopLabel $manager 'ManagementStatus' '已启动并重新连接'
    Close-DesktopPanel $manager 'ManagementWindow' 'CloseManagement'
    Write-Output 'Isolated backend updated, stopped and resumed from the desktop.'
}
function Test-DesktopManagement {
    Invoke-Button $window 'OpenAssignmentEditor'
    $editor = Get-DesktopPanel 'AssignmentEditorWindow' $reopened
    $item = (Read-Backend ($base + '/api/list?days=7')).rows | Where-Object { $_.title -like '*fixture作业*' } | Select-Object -First 1
    $assignment = $base + '/api/assignments/' + [Uri]::EscapeDataString($item.item_key)
    Wait-DesktopLabel $editor 'EditorStatus' '已读取'
    Set-DesktopText $editor 'ReviewDraft' 'Windows 正文复核'
    Invoke-Button $editor 'SaveReview'
    Wait-DesktopLabel $editor 'EditorStatus' '正文已保存'
    if ((Read-Backend ($assignment + '/content')).summary.text -ne 'Windows 正文复核') { throw 'Review was not persisted' }
    Invoke-Button $editor 'RestoreReview'
    Wait-DesktopLabel $editor 'EditorStatus' '已恢复自动正文'
    Select-DesktopTab $editor 'SupplementTab'
    Set-DesktopText $editor 'SupplementDraft' '桌面补充草稿'
    $current = (Read-Backend ($assignment + '/supplement')).supplement
    [void](Read-Backend ($assignment + '/supplement') (@{
        expected_revision = $current.revision; expected_identity_generation = $current.identity_generation
        text = '来自另一个窗口'; images = @()
    } | ConvertTo-Json -Compress))
    Invoke-Button $editor 'SaveSupplement'
    Wait-DesktopLabel $editor 'EditorStatus' '草稿保留'
    if ((Read-DesktopText $editor 'SupplementDraft') -ne '桌面补充草稿') { throw 'Conflict erased the supplement draft' }
    Invoke-Button $editor 'ReloadEditor'
    Wait-DesktopLabel $editor 'EditorStatus' '核对'
    Invoke-Button $editor 'SaveSupplement'
    Wait-DesktopLabel $editor 'EditorStatus' '补充已保存'
    if ((Read-Backend ($assignment + '/supplement')).supplement.text -ne '桌面补充草稿') { throw 'Reloaded supplement draft was not persisted' }
    $assets = (Read-Backend ($assignment + '/content')).asset_ids
    $bytes = $client.GetByteArrayAsync($base + '/api/assets/' + $assets[0]).GetAwaiter().GetResult()
    $stream = [IO.MemoryStream]::new([byte[]]$bytes)
    try {
        $image = [Windows.Media.Imaging.BitmapImage]::new()
        $image.BeginInit()
        $image.CacheOption = [Windows.Media.Imaging.BitmapCacheOption]::OnLoad
        $image.StreamSource = $stream
        $image.EndInit()
        [Windows.Clipboard]::SetImage($image)
    } finally { $stream.Dispose() }
    Invoke-Button $editor 'PasteSupplement'
    Invoke-Button $editor 'SaveSupplement'
    Wait-DesktopLabel $editor 'EditorStatus' '补充已保存'
    if ((Read-Backend ($assignment + '/supplement')).supplement.images.Count -ne 1) { throw 'Clipboard image did not persist with the supplement' }
    Select-DesktopTab $editor 'CropTab'
    Invoke-Button $editor 'AddRegion'
    Set-DesktopText $editor 'CropLeft' '0.1'
    Set-DesktopText $editor 'CropTop' '0.2'
    Set-DesktopText $editor 'CropRight' '0.8'
    Set-DesktopText $editor 'CropBottom' '0.9'
    Invoke-Button $editor 'SaveCrop'
    Wait-DesktopLabel $editor 'EditorStatus' '裁剪已保存'
    $view = (Read-Backend ($assignment + '/content')).view
    if ($view.regions.Count -ne 1 -or $view.regions[0].box[0] -ne 0.1 -or $view.regions[0].box[3] -ne 0.9) { throw 'Crop did not save normalized image coordinates' }
    Save-Window $reopened $editor 'desktop-crop'
    Invoke-Button $editor 'AddRegion'
    Invoke-Button $editor 'SaveCrop'
    [void](Wait-For 'two independently saved regions' {
        if ((Read-Backend ($assignment + '/content')).view.regions.Count -eq 2) { $true }
    })
    Invoke-Button $editor 'ResetCrop'
    Invoke-Button $editor 'SaveCrop'
    Wait-DesktopLabel $editor 'EditorStatus' '裁剪已保存'
    if ((Read-Backend ($assignment + '/content')).view.regions.Count) { throw 'Restoring original must clear crop regions' }
    Close-DesktopPanel $editor 'AssignmentEditorWindow' 'CloseEditor'

    Invoke-Button $window 'OpenManagement'
    $manager = Get-DesktopPanel 'ManagementWindow' $reopened
    Wait-DesktopLabel $manager 'ManagementStatus' '已读取'
    Set-DesktopText $manager 'ListCourse' '101'
    Invoke-Button $manager 'AddCourse'
    Wait-DesktopLabel $manager 'ManagementStatus' '名单已保存'
    if (-not ((Read-Backend ($base + '/api/blacklist?kind=course')).blacklist | Where-Object lid -eq '101')) { throw 'List mutation did not reach the backend' }
    Invoke-Button $manager 'RemoveCourse'
    Wait-DesktopLabel $manager 'ManagementStatus' '名单已保存'
    Select-DesktopTab $manager 'RulesTab'
    Set-DesktopText $manager 'RuleCourse' 'fixture课程 A'
    Set-DesktopText $manager 'RuleSampleText' '试算题目第一行'
    Invoke-Button $manager 'TryRule'
    Wait-DesktopLabel $manager 'RuleTrialResult' '试算题目第一行'
    $snapshot = Read-Backend ($base + '/api/course-rules')
    if ($snapshot.rules | Where-Object course -eq 'fixture课程 A') { throw 'Rule trial modified stored rules' }
    Invoke-Button $manager 'SaveRule'
    Wait-DesktopLabel $manager 'ManagementStatus' '课程规则已保存'
    Select-DesktopTab $manager 'AccountTab'
    Invoke-Button $manager 'CheckSchoolLogin'
    Wait-DesktopLabel $manager 'ManagementStatus' '已验证北化在线登录'
    Select-DesktopTab $manager 'WecomTab'
    Select-DesktopTab $manager 'SetupTab'
    Select-DesktopTab $manager 'ScheduleTab'
    Wait-DesktopLabel $manager 'ScheduleSummary' '首次发布'
    Set-DesktopText $manager 'ScheduleTime' '13:13'
    Invoke-Button $manager 'SaveSchedule'
    Wait-DesktopLabel $manager 'ManagementStatus' '定时设置未保存'
    Set-DesktopText $manager 'ScheduleTime' '10:30'
    Invoke-Button $manager 'SaveSchedule'
    Wait-DesktopLabel $manager 'ManagementStatus' '定时设置已保存'
    Wait-DesktopLabel $manager 'ScheduleSummary' '10:30'
    Save-Window $reopened $manager 'desktop-schedule'
    Set-DesktopText $manager 'ScheduleTime' 'abc'
    Invoke-Button $manager 'CancelSchedule'
    Confirm-DesktopPrompt '停用定时任务' $reopened
    Wait-DesktopLabel $manager 'ScheduleSummary' '定时发布未开启'
    Select-DesktopTab $manager 'HistoryTab'
    Wait-DesktopLabel $manager 'HistoryCount' '已显示 20 条'
    Invoke-Button $manager 'MoreHistory'
    [void](Wait-For 'older native history page' {
        $text = (Find-Element $manager 'HistoryCount').Current.Name
        if ($text -match ' (\d+) ' -and [int]$Matches[1] -gt 20) { $true }
    })
    Select-DesktopTab $manager 'RuntimeTab'
    Wait-DesktopLabel $manager 'RuntimeSummary' '运行版本'
    Close-DesktopPanel $manager 'ManagementWindow' 'CloseManagement'
    [void](Wait-For 'main window list ready after editing' {
        $state = Find-Element $window 'ConsoleStatus'
        if ($window.Current.IsEnabled -and $state -and $state.Current.Name -like '*本地缓存*') { $true }
    } 15)
    Write-Output 'Desktop phase 3 passed: native editor, draft conflict, normalized crop and management paths.'
}
