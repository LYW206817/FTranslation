; 桌面安装器与无载荷本地预览使用同一套样式、任务和背景。
[Setup]
WizardStyle=modern dynamic polar hidebevels
WizardBackColor=#FFFFFF
WizardBackColorDynamicDark=#101B2E
DefaultDialogFontName=Microsoft YaHei UI
ShowLanguageDialog=no
SetupIconFile=..\assets\icon\FastTranslation.ico
; 高对比度、非应用内的静默安装与指定任务的命令行沿用内置向导。
WizardImageFile=..\assets\installer\wizard-240x459.png,..\assets\installer\wizard-336x643.png,..\assets\installer\wizard-403x772.png
WizardSmallImageFile=..\assets\installer\small-116.png,..\assets\installer\small-147.png,..\assets\installer\small-159.png
WizardImageStretch=yes

[Languages]
Name: "zh"; MessagesFile: "Languages\ChineseSimplified.isl"

[Messages]
zh.DiskSpaceMBLabel=所需空间 [mb] MB
zh.DiskSpaceGBLabel=所需空间 [gb] GB

[CustomMessages]
zh.CreateDesktopIcon=创建桌面快捷方式

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked
Name: "autostart"; Description: "开机时自动启动 {#AppName}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked
Name: "statistics"; Description: "允许匿名统计安装、升级及启动情况（可在设置中关闭）"; GroupDescription: "可选统计"; Flags: unchecked

[Files]
; 放在大载荷之前，SolidCompression 下首屏无需解压应用文件。
Source: "..\assets\installer\c4-light.png"; Flags: dontcopy
Source: "..\assets\installer\c4-dark.png"; Flags: dontcopy
Source: "..\assets\installer\update-light.png"; Flags: dontcopy
Source: "..\assets\installer\update-dark.png"; Flags: dontcopy
