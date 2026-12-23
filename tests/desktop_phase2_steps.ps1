function Test-DesktopDaily {
    function Assert-Text($Window, [string]$Id, [string]$Text, [int]$Seconds = 12) {
        [void](Wait-For "$Id matching $Text" {
            $element = Find-Element $Window $Id
            if ($element -and $element.Current.Name -like "*$Text*" -and -not $element.Current.IsOffscreen) { $element }
        } $Seconds)
    }
    function Set-Field($Window, [string]$Id, [string]$Value) {
        $field = Wait-For $Id { Find-Element $Window $Id }
        $field.GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).SetValue($Value)
    }
    $dailyProcess = $null
    try {
        Invoke-Button $window 'FetchButton'
        try { Assert-Text $window 'TaskProgress' '正在自动续登' }
        catch {
            $status = Find-Element $window 'ConsoleStatus'
            $progress = Find-Element $window 'TaskProgress'
            $trace = Read-Backend ($base + '/api/runs?limit=5')
            $latest = @($trace.active) + @($trace.history) | Where-Object op -eq 'fetch' | Select-Object -First 1
            $summary = if ($latest) { "$($latest.status): $($latest.summary.error)" } else { 'no fetch run' }
            throw "Scan did not expose the login step. Status: $($status.Current.Name). Progress: $($progress.Current.Name). Backend: $summary"
        }
        Close-Desktop $reopened
        $dailyProcess = Start-Desktop $fixtureInfo.port
        $view = Open-Window $dailyProcess
        Assert-Text $view 'TaskProgress' '检索北化在线'
        Set-Field $view 'SearchBox' '待补正文作业'
        Assert-Text $view 'DetailHeading' '待补正文作业'
        Assert-Text $view 'DetailBody' '隔离正文补齐完成' 20
        Write-Output 'Scan survived the window restart and completed the missing body.'
        Set-Field $view 'SearchBox' 'fixture作业'
        Assert-Text $view 'DetailHeading' 'fixture作业'

        Invoke-Button $view 'RetryCourse'
        Assert-Text $view 'ConsoleStatus' '课程检索完成'
        Invoke-Button $view 'RefreshBody'
        Assert-Text $view 'DetailBody' '单条正文刷新完成'

        Invoke-Button $view 'AddManual'
        Set-Field $view 'ManualCourse' '本机验收'
        Set-Field $view 'ManualTitle' '新手动作业'
        Set-Field $view 'ManualDate' ((Get-Date).AddDays(1).ToString('yyyy/MM/dd'))
        Set-Field $view 'ManualTime' '23:59'
        Set-Field $view 'ManualNote' '本地备注'
        Invoke-Button $view 'ManualSave'
        Set-Field $view 'SearchBox' '新手动作业'
        Assert-Text $view 'DetailBody' '本地备注'
        Invoke-Button $view 'EditManual'
        Set-Field $view 'ManualNote' '修改后的备注'
        Invoke-Button $view 'ManualSave'
        Assert-Text $view 'DetailBody' '修改后的备注'
        Invoke-Button $view 'CompleteManual'
        Invoke-Button $view 'ConfirmOperation'
        Assert-Text $view 'ConsoleStatus' '手动作业已标记完成'
        Assert-Text $view 'EmptyList' '没有匹配'

        Set-Field $view 'SearchBox' '示例手动作业'
        Assert-Text $view 'DetailHeading' '示例手动作业'
        Invoke-Button $view 'RemoveManual'
        Invoke-Button $view 'ConfirmOperation'
        Assert-Text $view 'ConsoleStatus' '手动作业已删除'
        Assert-Text $view 'EmptyList' '没有匹配'
        Write-Output 'Manual add, edit, completion and removal are visible in the refreshed list.'

        Set-Field $view 'SearchBox' 'fixture作业'
        Assert-Text $view 'DetailHeading' 'fixture作业'
        Invoke-Button $view 'ReminderToggle'
        Invoke-Button $view 'ConfirmOperation'
        Assert-Text $view 'AudienceStatus' '已跳过'
        Invoke-Button $view 'ReminderToggle'
        Assert-Text $view 'AudienceStatus' '进入班级提醒'

        $before = Read-Backend ($base + '/api/runs?limit=30')
        $publishCount = @($before.history | Where-Object op -eq 'publish').Count
        Invoke-Button $view 'PreviewButton'
        Assert-Text $view 'PreviewStatus' '仅本地预览'
        Invoke-Button $view 'PublishButton'
        Assert-Text $view 'ConfirmationText' '班级提醒'
        Assert-Text $view 'ConfirmationText' '个人提醒'
        Invoke-Button $view 'CancelOperation'
        $cancel = Read-Backend ($base + '/api/runs?limit=30')
        if (@($cancel.history | Where-Object op -eq 'publish').Count -ne $publishCount) {
            throw 'Cancel must not submit a publication task'
        }
        Invoke-Button $view 'PublishButton'
        Invoke-Button $view 'ConfirmOperation'
        Assert-Text $view 'ConsoleStatus' '班级提醒：发送成功' 20
        Assert-Text $view 'ConsoleStatus' '个人提醒：发送失败'
        Save-Window $dailyProcess $view 'desktop-daily'

        Invoke-Button $view 'PreviewButton'
        Invoke-Button $view 'PublishButton'
        Invoke-Button $view 'ConfirmOperation'
        $after = Wait-For 'one recorded publication after the lost acknowledgement' {
            $current = Read-Backend ($base + '/api/runs?limit=30')
            if (@($current.history | Where-Object op -eq 'publish').Count -ge ($publishCount + 2)) { $current }
        } 20
        Assert-Text $view 'ConsoleStatus' '班级提醒：发送成功'
        if (@($after.history | Where-Object op -eq 'publish').Count -ne ($publishCount + 2)) {
            throw 'The lost acknowledgement must still correspond to a single task'
        }
        Write-Output 'Desktop phase 2 passed: scan recovery, content, course retry, manual records, exclusion, confirmation, split delivery results and a lost publication acknowledgement.'
    } catch {
        if ($view) {
            $status = Find-Element $view 'ConsoleStatus'
            if ($status) { Write-Output "Window status: $($status.Current.Name)" }
        }
        throw
    } finally {
        if ($dailyProcess) { Close-Desktop $dailyProcess; $dailyProcess.Dispose() }
    }
}
