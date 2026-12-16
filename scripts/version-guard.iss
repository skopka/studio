[CustomMessages]
en.NewerStudio=Skopka Studio %1 is already installed. This installer contains version %2. To keep the newer version, setup has stopped. Download version %1 or later.
ru.NewerStudio=Уже установлена Skopka Studio %1. Этот установщик содержит версию %2. Установка остановлена, чтобы сохранить более новую версию. Скачайте версию %1 или новее.
en.UnknownStudio=Setup could not verify the installed version of Skopka Studio. No files have been replaced. Check the installation folder.
ru.UnknownStudio=Не удалось проверить версию установленной Skopka Studio. Файлы не заменены. Проверьте папку установки.

[Code]
// Compare the release number first. A stable release follows every beta of the same version.
function ParseStudioVersion(Value: String; var Base: Int64; var Stage: Integer): Boolean;
var
  P: Integer;
  Suffix: String;
begin
  Result := False;
  P := Pos('-beta.', Value);
  Stage := 2147483647;
  if P > 0 then begin
    Suffix := Copy(Value, P + 6, Length(Value));
    Stage := StrToIntDef(Suffix, 0);
    if (Stage < 1) or (IntToStr(Stage) <> Suffix) then Exit;
    Value := Copy(Value, 1, P - 1);
  end;
  if not StrToVersion(Value, Base) then Exit;
  Result := VersionToStr(Base) = Value + '.0';
end;

function CheckStudioVersion(Installed: String): String;
var
  OldBase, NewBase: Int64;
  OldStage, NewStage, Order: Integer;
begin
  Result := CustomMessage('UnknownStudio');
  if not ParseStudioVersion(Installed, OldBase, OldStage) then Exit;
  if not ParseStudioVersion('{#ProductVersion}', NewBase, NewStage) then Exit;
  Result := '';
  Order := ComparePackedVersion(OldBase, NewBase);
  if (Order > 0) or ((Order = 0) and (OldStage > NewStage)) then
    Result := FmtMessage(CustomMessage('NewerStudio'), [Installed, '{#ProductVersion}']);
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  Marker, Registered: String;
  Contents: AnsiString;
begin
  Result := '';
  // Changing the destination still replaces the shared uninstall registration.
  if RegQueryStringValue(HKCU, 'Software\Microsoft\Windows\CurrentVersion\Uninstall\{#StudioAppId}_is1',
                         'DisplayVersion', Registered) then
    Result := CheckStudioVersion(Trim(Registered));

  Marker := ExpandConstant('{app}\studio.install');
  if (Result = '') and FileExists(Marker) then begin
    if LoadStringFromFile(Marker, Contents) then
      Result := CheckStudioVersion(Trim(String(Contents)))
    else
      Result := CustomMessage('UnknownStudio');
  end;
  if (Result = '') and not FileExists(Marker) and (Registered = '') and
     FileExists(ExpandConstant('{app}\Skopka.Studio.exe')) then
    Result := CustomMessage('UnknownStudio');
  if Result <> '' then Log(Result);
end;
