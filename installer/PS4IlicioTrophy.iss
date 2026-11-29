#define MyAppName "PS4 Ilicio Trophy"
#define MyAppVersion "1.0.0"
#define MyAppPublisher "Ilício Júnior · PS4 Ilicio Trophy"
#define MyAppExeName "PS4Trophy.exe"

[Setup]
AppId={{B4A83F2D-7A1E-4D1F-9B66-31C8D5E91001}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppPublisher={#MyAppPublisher}
DefaultDirName={autopf}\{#MyAppName}
DefaultGroupName={#MyAppName}
DisableProgramGroupPage=yes
ArchitecturesAllowed=x86compatible x64compatible
MinVersion=10.0.19041
PrivilegesRequired=admin
PrivilegesRequiredOverridesAllowed=dialog
OutputDir=..\artifacts\installer
OutputBaseFilename=PS4IlicioTrophy-Setup-{#MyAppVersion}
SetupIconFile=..\imagens\icone.ico
UninstallDisplayIcon={app}\{#MyAppExeName}
WizardImageFile=assets\wizard-side-100.bmp,assets\wizard-side-150.bmp,assets\wizard-side-200.bmp
WizardSmallImageFile=assets\wizard-small-100.bmp,assets\wizard-small-150.bmp,assets\wizard-small-200.bmp
WizardImageStretch=no
Compression=lzma2
SolidCompression=yes
WizardStyle=modern
CloseApplications=yes
RestartApplications=no

[Languages]
Name: "ptbr"; MessagesFile: "compiler:Languages\BrazilianPortuguese.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"

[Files]
Source: "assets\console-ps4-banner.bmp"; Flags: dontcopy
Source: "assets\wizard-logo-100.bmp"; Flags: dontcopy
Source: "assets\wizard-logo-150.bmp"; Flags: dontcopy
Source: "assets\wizard-logo-200.bmp"; Flags: dontcopy
Source: "..\artifacts\publish\win-x86\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{group}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; IconFilename: "{app}\icone.ico"
Name: "{group}\{cm:UninstallProgram,{#MyAppName}}"; Filename: "{uninstallexe}"
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; IconFilename: "{app}\icone.ico"; Tasks: desktopicon

[Run]
Filename: "{app}\{#MyAppExeName}"; Description: "{cm:LaunchProgram,{#StringChange(MyAppName, '&', '&&')}}"; Flags: nowait postinstall skipifsilent

[Code]
var
  ConsolesBannerImage: TBitmapImage;
  InstallPercentLabel: TNewStaticText;

procedure InitializeWizard();
var
  LogoFileName: string;
  TopY, AvailH, AvailW, MaxW, BannerWidth, BannerHeight: Integer;
begin
  { Tela final (wpFinished): exibe o logo e mensagem de conclusão sem a imagem dos consoles }
  if WizardForm.WizardBitmapImage2.Width >= 280 then
    LogoFileName := 'wizard-logo-200.bmp'
  else if WizardForm.WizardBitmapImage2.Width >= 200 then
    LogoFileName := 'wizard-logo-150.bmp'
  else
    LogoFileName := 'wizard-logo-100.bmp';

  ExtractTemporaryFile(LogoFileName);
  WizardForm.WizardBitmapImage2.Stretch := True;
  WizardForm.WizardBitmapImage2.Bitmap.LoadFromFile(ExpandConstant('{tmp}\' + LogoFileName));

  { Tela de progresso (wpInstalling): percentual ao lado da barra de status e console-ps4 abaixo }
  WizardForm.ProgressGauge.Width := WizardForm.InstallingPage.ClientWidth - WizardForm.ProgressGauge.Left - ScaleX(52);

  InstallPercentLabel := TNewStaticText.Create(WizardForm);
  InstallPercentLabel.Parent := WizardForm.InstallingPage;
  InstallPercentLabel.AutoSize := False;
  InstallPercentLabel.Width := ScaleX(44);
  InstallPercentLabel.Height := WizardForm.ProgressGauge.Height;
  InstallPercentLabel.Left := WizardForm.ProgressGauge.Left + WizardForm.ProgressGauge.Width + ScaleX(8);
  InstallPercentLabel.Top := WizardForm.ProgressGauge.Top + ScaleY(2);
  InstallPercentLabel.Font.Style := [fsBold];
  InstallPercentLabel.Caption := '0%';

  ExtractTemporaryFile('console-ps4-banner.bmp');

  TopY := WizardForm.ProgressGauge.Top + WizardForm.ProgressGauge.Height + ScaleY(12);
  AvailW := WizardForm.InstallingPage.ClientWidth;
  MaxW := AvailW - ScaleX(16);
  AvailH := WizardForm.InstallingPage.ClientHeight - TopY - ScaleY(6);

  if AvailH > ScaleY(40) then
  begin
    BannerHeight := AvailH;
    BannerWidth := (BannerHeight * 820) div 394;
    if BannerWidth > MaxW then
    begin
      BannerWidth := MaxW;
      BannerHeight := (BannerWidth * 394) div 820;
    end;

    ConsolesBannerImage := TBitmapImage.Create(WizardForm);
    ConsolesBannerImage.Parent := WizardForm.InstallingPage;
    ConsolesBannerImage.Bitmap.LoadFromFile(ExpandConstant('{tmp}\console-ps4-banner.bmp'));
    ConsolesBannerImage.AutoSize := False;
    ConsolesBannerImage.Stretch := True;
    ConsolesBannerImage.Width := BannerWidth;
    ConsolesBannerImage.Height := BannerHeight;
    ConsolesBannerImage.Left := (AvailW - BannerWidth) div 2;
    ConsolesBannerImage.Top := TopY + ((AvailH - BannerHeight) div 2);
  end;
end;

procedure CurInstallProgressChanged(CurProgress, MaxProgress: Integer);
var
  Pct: Integer;
begin
  if (InstallPercentLabel <> nil) and (MaxProgress > 0) then
  begin
    Pct := (CurProgress * 100) div MaxProgress;
    if Pct < 0 then Pct := 0;
    if Pct > 100 then Pct := 100;
    InstallPercentLabel.Caption := IntToStr(Pct) + '%';
  end;
end;
