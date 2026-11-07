param([Parameter(Mandatory=$true)][ValidatePattern('^[a-p]{32}$')][string]$ExtensionId)
$ErrorActionPreference='Stop'
$hostName='com.studysub.captions'
$exe=[IO.Path]::GetFullPath((Join-Path $PSScriptRoot 'StudySub.ExtensionHost.exe'))
if(-not(Test-Path -LiteralPath $exe -PathType Leaf)){throw '请从完整 StudySub 本地组件目录运行。'}
$manifest=[IO.Path]::GetFullPath((Join-Path $PSScriptRoot ($hostName+'.json')))
$json=@{name=$hostName;description='StudySub Windows captions companion';path=$exe;type='stdio';allowed_origins=@("chrome-extension://$ExtensionId/")} | ConvertTo-Json
[IO.File]::WriteAllText($manifest,$json,[Text.UTF8Encoding]::new($false))
$provider=@{Namespace='root/default';ClassName='StdRegProv'}
foreach($browser in @('Microsoft\Edge','Google\Chrome')){
    $subKey='Software\'+$browser+'\NativeMessagingHosts\'+$hostName
    $key='HKCU:\'+$subKey
    New-Item -Path $key -Force | Out-Null
    Set-Item -LiteralPath $key -Value $manifest
    $userHiveKey=[Security.Principal.WindowsIdentity]::GetCurrent().User.Value+'\'+$subKey
    $created=Invoke-CimMethod @provider -MethodName CreateKey -Arguments @{hDefKey=[uint32]2147483651;sSubKeyName=$userHiveKey}
    if($created.ReturnValue -ne 0){throw ("$browser 注册服务创建失败："+$created.ReturnValue)}
    $written=Invoke-CimMethod @provider -MethodName SetStringValue -Arguments @{hDefKey=[uint32]2147483651;sSubKeyName=$userHiveKey;sValueName='';sValue=$manifest}
    if($written.ReturnValue -ne 0){throw ("$browser 注册服务写入失败："+$written.ReturnValue)}
    $verified=Invoke-CimMethod @provider -MethodName GetStringValue -Arguments @{hDefKey=[uint32]2147483651;sSubKeyName=$userHiveKey;sValueName=''}
    if($verified.ReturnValue -ne 0 -or $verified.sValue -ne $manifest){throw "$browser 独立 Windows 注册服务读回不一致，未确认注册成功。"}
}
Write-Output 'StudySub 已为 Edge 和 Chrome 注册并通过独立 Windows 服务验证。日常无需重复注册；移动目录或更换扩展 ID 后再配置。仅修改当前用户的此组件注册项。'
