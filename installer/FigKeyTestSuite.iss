; FigKey Test Suite 安装包（Inno Setup 6）
; 用法：ISCC.exe /DSourceDir=<dotnet publish 输出目录> /DAppVersion=1.2.25 installer\FigKeyTestSuite.iss
; 发布命令：dotnet publish src/FigKeyTestSuite.App/FigKeyTestSuite.App.csproj -c Release -r win-x64 --self-contained true -o <SourceDir>

#ifndef SourceDir
  #error 需要通过 /DSourceDir=... 指定 dotnet publish 输出目录
#endif
#ifndef AppVersion
  #define AppVersion "1.2.25"
#endif
#ifndef OutputDir
  #define OutputDir "..\dist"
#endif

#define AppName "FigKey Test Suite"
#define AppExe "FigKey Test Suite.exe"

[Setup]
AppId={{6F1D2C5B-8E4A-4C1F-9A7B-3D2E5F8C9A10}
AppName={#AppName}
AppVersion={#AppVersion}
AppVerName={#AppName} {#AppVersion}
VersionInfoVersion={#AppVersion}
AppPublisher=FigKey Technologies
DefaultDirName={autopf}\{#AppName}
DefaultGroupName={#AppName}
DisableProgramGroupPage=yes
; 默认按当前用户安装（无需管理员，安装到 %LocalAppData%\Programs），
; 安装向导中可选择“为所有用户安装”（此时才需要 UAC 提权，安装到 Program Files）。
PrivilegesRequired=lowest
PrivilegesRequiredOverridesAllowed=dialog commandline
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
OutputDir={#OutputDir}
OutputBaseFilename=FigKeyTestSuite_Setup_{#AppVersion}
SetupIconFile=..\src\FigKeyTestSuite.App\Assets\FigKeyLogo.ico
UninstallDisplayIcon={app}\{#AppExe}
Compression=lzma2/ultra64
SolidCompression=yes
WizardStyle=modern
CloseApplications=yes

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"

[Dirs]
; 软件会在安装目录下保存台架配置 / 脚本 / 仪器数据，普通用户需可写。
; 为所有用户安装到 Program Files 时由这里授予 Users 修改权限；按当前用户安装时目录本就归当前用户所有。
; 工程文件、结果库、日志、报告分别写入用户自选位置、%LocalAppData%\FigKeyTestSuite 与 文档\FigKeyTestSuite，不需要管理员权限。
Name: "{app}\profiles"; Permissions: users-modify
Name: "{app}\scripts"; Permissions: users-modify
Name: "{app}\projects"; Permissions: users-modify
Name: "{app}\data"; Permissions: users-modify

[InstallDelete]
; 只移除路径和 SHA-256 同时匹配的原版预置文件。
Type: files; Name: "{app}\scripts\Test Power\1P - 副本.xlsx"; Check: IsOriginalScript('Test Power\1P - 副本.xlsx', '9AE9FE48188A281CE9150505E7F08F518222D45DEDE4BFE4154A831357D99497')
Type: files; Name: "{app}\scripts\Test Power\1P.xlsx"; Check: IsOriginalScript('Test Power\1P.xlsx', 'F63A89E500D3135A32588B4F01DCB47D8AF9001FB406DD30C0F7EDD2E8A45086')
Type: files; Name: "{app}\scripts\Test Power\5P-8397.xlsx"; Check: IsOriginalScript('Test Power\5P-8397.xlsx', 'CCE16D58C7945A96FB9E1E517548304CC3EF20D3DCB0E037C0AAB915C31F0AFC')
Type: files; Name: "{app}\scripts\Test Power\5P-HT.xlsx"; Check: IsOriginalScript('Test Power\5P-HT.xlsx', '3EC50A34940852FA7EE9CBE8A9169F7969BF02934B33AAB8A562F523B3A26544')
Type: files; Name: "{app}\scripts\Test Power\HTD-82.xlsx"; Check: IsOriginalScript('Test Power\HTD-82.xlsx', '78D94D921454289A8418EA6767235F7D890E6A1894A606C8340B2CE476C4B257')
Type: files; Name: "{app}\scripts\Test Power\HTD.xlsx"; Check: IsOriginalScript('Test Power\HTD.xlsx', 'AF4E9A9AFFE6F6BDCD482A2522B44FA43BF14CCA7247C7E8174345895FBB20D6')
Type: files; Name: "{app}\scripts\Test Power\LT_WakeUp.xlsx"; Check: IsOriginalScript('Test Power\LT_WakeUp.xlsx', 'A902C249F97AD95C6B167AC96C5A9299216CC21C18E9D1E0661BD3B9246BE324')
Type: files; Name: "{app}\scripts\Test Power\MNOT.xlsx"; Check: IsOriginalScript('Test Power\MNOT.xlsx', 'D9718C3597C34BE9035EBACA1BCF8CD6924A655BFCEF81717D7BB8F34D2F4DFB')
Type: files; Name: "{app}\scripts\Test Power\PTC.xlsx"; Check: IsOriginalScript('Test Power\PTC.xlsx', 'DA6B8B1514142AC92530C40239B41E3955E348D227AAC0483445E99D6E833CD6')
Type: files; Name: "{app}\scripts\Test Power\RT.xlsx"; Check: IsOriginalScript('Test Power\RT.xlsx', '0B56B7DF89D26C8759CEC4133DBAE2CEC9ABD14271B5D085CFC39847AE173601')
Type: files; Name: "{app}\scripts\Test Power\TCPD.xlsx"; Check: IsOriginalScript('Test Power\TCPD.xlsx', '5AAE8BB7FD05E5515B3DBBB0A0926E72A76330809CA24B856602D76980501564')
Type: files; Name: "{app}\scripts\Test Power\VTC - 副本.xlsx"; Check: IsOriginalScript('Test Power\VTC - 副本.xlsx', '0AE0517DCAA606EE004C286BA6C2955B3DAD543156D3549FDA3DC7627C81BAE7')
Type: files; Name: "{app}\scripts\Test Power\VTC.xlsx"; Check: IsOriginalScript('Test Power\VTC.xlsx', 'C6B3FBDF2157ACFE1C0CD84A1F6263D82D8897E21E5A36B4322EFC6711274FF0')
Type: files; Name: "{app}\scripts\Test Power\dianceshi.xlsx"; Check: IsOriginalScript('Test Power\dianceshi.xlsx', 'DAA8D5AD9B1F840C30F8E1CD3703C334522518524D7A3F92FB2BE1E5F5FDC75D')
Type: files; Name: "{app}\scripts\Test Sequence\DV-DebugTemplate-AutoTest.xlsx"; Check: IsOriginalScript('Test Sequence\DV-DebugTemplate-AutoTest.xlsx', '7A93D41C832A0C91EFCCB0CEB8B4ACD1C22DC84D4523BEB2D9D7EFC20BDB48C6')
Type: files; Name: "{app}\scripts\Test Sequence\SGM8397-Official-DV_SequenceV1.0-Unstress.xlsx"; Check: IsOriginalScript('Test Sequence\SGM8397-Official-DV_SequenceV1.0-Unstress.xlsx', 'A77DE21B09EE69FB38AFE54790EA0C3D8572D77F62A5AB51ED6D475470E22FA8')
Type: files; Name: "{app}\scripts\Test Sequence\SGM8397-Official-DV_SequenceV1.0-stress.xlsx"; Check: IsOriginalScript('Test Sequence\SGM8397-Official-DV_SequenceV1.0-stress.xlsx', '0E2CBCA65B4E0579615E1BBEDE9B538A70A7677B0D3C72695673E6BB16FD1C0C')
Type: files; Name: "{app}\scripts\Test Sequence\SGM8397-Official-DV_SequenceV2.0-Unstress.xlsx"; Check: IsOriginalScript('Test Sequence\SGM8397-Official-DV_SequenceV2.0-Unstress.xlsx', 'E3B96F51E17ED8D40077A2FAEF0F409D894327649C92EFC9B1CF81C3BD347953')
Type: files; Name: "{app}\scripts\Test Sequence\SGM8397-PreDV2-SequenceV3.0.xlsx"; Check: IsOriginalScript('Test Sequence\SGM8397-PreDV2-SequenceV3.0.xlsx', 'D486A4A61BD8C5B3AC220EF77FBD2D4885ECA2980242165526AC09C7E10652C1')
Type: files; Name: "{app}\scripts\Test Sequence\SGM8397-PreDV2-SequenceV3.1.xlsx"; Check: IsOriginalScript('Test Sequence\SGM8397-PreDV2-SequenceV3.1.xlsx', '241DFCB2D3F45D6A4D410D7B9B5DA6B007BA2360C38146C8F1FF13E064DA531B')
Type: files; Name: "{app}\scripts\Test Sequence\SGM8397-PreDV2-SequenceV3.2.xlsx"; Check: IsOriginalScript('Test Sequence\SGM8397-PreDV2-SequenceV3.2.xlsx', '58A3453518EE73A7FA7FEBD7DF296BACB193785B68731FB13111AA473B51ED2E')
Type: files; Name: "{app}\scripts\Test Sequence\SGM8397-PreDV2-SequenceV3.4-Unstress.xlsx"; Check: IsOriginalScript('Test Sequence\SGM8397-PreDV2-SequenceV3.4-Unstress.xlsx', '10D148927ABED7E07D84046589B9F2561808402E44165576F4125B6453A287AC')
Type: files; Name: "{app}\scripts\Test Sequence\SGM8397-PreDV2-SequenceV3.4.xlsx"; Check: IsOriginalScript('Test Sequence\SGM8397-PreDV2-SequenceV3.4.xlsx', '4813AEFE6E664FAF9C21EC01B9BB60E218263752D94B60E0E18692C591E3C8CB')
Type: files; Name: "{app}\scripts\Test Sequence\SGM8397-PreDV2-SequenceV3.5-Unstress.xlsx"; Check: IsOriginalScript('Test Sequence\SGM8397-PreDV2-SequenceV3.5-Unstress.xlsx', '37A3F169ECC9404387B24B2A39E33FB04E5E15D70C4A717962668DB3DA0BECF1')
Type: files; Name: "{app}\scripts\Test Sequence\SGM8397-PreDV2-SequenceV3.5.xlsx"; Check: IsOriginalScript('Test Sequence\SGM8397-PreDV2-SequenceV3.5.xlsx', 'A9012A925482F16A08C979CF028C87D94844BF5B970B284FD364FB1365FF96E0')
Type: files; Name: "{app}\scripts\Test Sequence\debug (3).xlsx"; Check: IsOriginalScript('Test Sequence\debug (3).xlsx', 'B29816BBD754403F9B8874FE7C4F6C63AF202386DA97641ADEE4501FB2B99C65')
Type: dirifempty; Name: "{app}\scripts\Test Power"
Type: dirifempty; Name: "{app}\scripts\Test Sequence"

[Files]
Source: "{#SourceDir}\*"; DestDir: "{app}"; Excludes: "profiles\*,projects\*,scripts\*"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "{#SourceDir}\scripts\*"; DestDir: "{app}\scripts"; Flags: onlyifdoesntexist recursesubdirs createallsubdirs
Source: "{#SourceDir}\profiles\*"; DestDir: "{app}\profiles"; Flags: onlyifdoesntexist recursesubdirs createallsubdirs
; 默认工程与台架序列：现场修改过的工程文件升级时保留
Source: "{#SourceDir}\projects\*"; DestDir: "{app}\projects"; Flags: onlyifdoesntexist recursesubdirs createallsubdirs

[Icons]
Name: "{group}\{#AppName}"; Filename: "{app}\{#AppExe}"
Name: "{group}\{cm:UninstallProgram,{#AppName}}"; Filename: "{uninstallexe}"
Name: "{autodesktop}\{#AppName}"; Filename: "{app}\{#AppExe}"; Tasks: desktopicon

[Run]
Filename: "{app}\{#AppExe}"; Description: "{cm:LaunchProgram,{#AppName}}"; Flags: nowait postinstall skipifsilent runasoriginaluser

[Code]
function IsOriginalScript(RelativePath, ExpectedHash: String): Boolean;
var
  FileName: String;
begin
  Result := False;
  FileName := ExpandConstant('{app}\scripts\') + RelativePath;
  if not FileExists(FileName) then Exit;
  try
    Result := CompareText(GetSHA256OfFile(FileName), ExpectedHash) = 0;
  except
    Log('Could not verify legacy script: ' + FileName);
  end;
  if not Result then Log('Preserving local script: ' + FileName);
end;
