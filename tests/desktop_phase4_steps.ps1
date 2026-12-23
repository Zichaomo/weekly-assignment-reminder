function Focus-ParallelAssignment($Panel, [string]$Title) {
    Set-DesktopText $Panel 'SearchBox' $Title
    Wait-DesktopLabel $Panel 'DetailHeading' $Title
}

function Test-DesktopParallel {
    $scheduleBefore = (Read-Backend ($base + '/api/schedule?refresh=1')) | ConvertTo-Json -Depth 8 -Compress
    Focus-ParallelAssignment $window 'fixture作业'
    Invoke-Button $window 'OpenAssignmentEditor'
    $editor = Get-DesktopPanel 'AssignmentEditorWindow' $reopened
    Wait-DesktopLabel $editor 'EditorStatus' '已读取'
    Select-DesktopTab $editor 'CropTab'
    Invoke-Button $editor 'AddRegion'
    Set-DesktopText $editor 'CropLeft' '0.1'
    Set-DesktopText $editor 'CropTop' '0.2'
    Set-DesktopText $editor 'CropRight' '0.8'
    Set-DesktopText $editor 'CropBottom' '0.9'
    Invoke-Button $editor 'SaveCrop'
    Wait-DesktopLabel $editor 'EditorStatus' '裁剪已保存'
    Close-DesktopPanel $editor 'AssignmentEditorWindow' 'CloseEditor'
    Focus-ParallelAssignment $window '示例手动作业'
    Invoke-Button $window 'EditManual'
    Set-DesktopText $window 'ManualNote' '桌面端保存的兼容备注'
    Invoke-Button $window 'ManualSave'
    Wait-DesktopLabel $window 'DetailBody' '桌面端保存的兼容备注'

    & node -e "const {spawnSync}=require('node:child_process'); const r=spawnSync(process.execPath,process.argv.slice(1),{stdio:'inherit',timeout:35000,windowsHide:true});if(r.error)console.error(r.error.message);process.exit(r.status??1);" (Join-Path $PSScriptRoot 'browser_desktop_parallel.js') $base $fixtureInfo.item_key
    if ($LASTEXITCODE) { throw 'Web rollback did not support the same data' }
    if ($reopened.HasExited) { throw 'The desktop did not stay open while the Web edited the shared backend' }
    Close-Desktop $reopened
    if ((Read-Backend ($base + '/api/runtime')).pid -ne $runtime.pid) { throw 'Cutover changed the fixture backend PID' }
    $afterWeb = Start-Desktop $fixtureInfo.port
    $script:processes += $afterWeb
    $desk = Open-Window $afterWeb
    $verified = $false
    try {
        Focus-ParallelAssignment $desk '示例手动作业'
        Wait-DesktopLabel $desk 'DetailBody' '从网页回退后保存的备注'
        Focus-ParallelAssignment $desk 'fixture作业'
        Invoke-Button $desk 'OpenAssignmentEditor'
        $editor = Get-DesktopPanel 'AssignmentEditorWindow' $afterWeb
        Wait-DesktopLabel $editor 'EditorStatus' '已读取'
        Select-DesktopTab $editor 'CropTab'
        $x = [double]::Parse((Read-DesktopText $editor 'CropLeft'), [Globalization.CultureInfo]::InvariantCulture)
        if ([Math]::Abs($x - 0.25) -ge 0.02) { throw 'Native reopen did not read the Web crop' }
        Save-Window $afterWeb $editor 'shared-crop-desktop'
        Close-DesktopPanel $editor 'AssignmentEditorWindow' 'CloseEditor'
        Invoke-Button $desk 'OpenRuns'
        $manager = Get-DesktopPanel 'ManagementWindow' $afterWeb
        Wait-DesktopLabel $manager 'HistoryDetail' '保存裁剪'
        Close-DesktopPanel $manager 'ManagementWindow' 'CloseManagement'
        $verified = $true
    } finally { if ($verified) { Close-Desktop $afterWeb } }
    $scheduleAfter = (Read-Backend ($base + '/api/schedule?refresh=1')) | ConvertTo-Json -Depth 8 -Compress
    if ($scheduleAfter -cne $scheduleBefore) { throw 'Switching clients altered the fixture schedule' }
    Write-Output 'Desktop and Web shared the same legacy manual record, crop, run history and unchanged schedule.'
}
