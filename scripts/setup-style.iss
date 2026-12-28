[Messages]
en.ButtonBack=&Back
ru.ButtonBack=&Назад
en.ButtonNext=&Next
ru.ButtonNext=&Далее
en.WizardSelectDir=Installation folder
ru.WizardSelectDir=Папка установки
en.SelectDirDesc=Choose where to install Skopka Studio.
ru.SelectDirDesc=Выберите, куда установить Skopka Studio.
en.WizardSelectTasks=Shortcuts
ru.WizardSelectTasks=Ярлыки
en.SelectTasksDesc=Skopka Studio will appear in the Start menu.
ru.SelectTasksDesc=Skopka Studio появится в меню «Пуск».
en.WizardReady=Ready to install
ru.WizardReady=Всё готово к установке
en.ReadyLabel1=Review your settings before installing Skopka Studio.
ru.ReadyLabel1=Проверьте параметры установки Skopka Studio.
en.WizardPreparing=Checking files
ru.WizardPreparing=Проверка файлов
en.PreparingDesc=Preparing to install Skopka Studio.
ru.PreparingDesc=Подготовка к установке Skopka Studio.
en.ApplicationsFound=Save your work before continuing. If Studio is in the system tray, right-click its icon and choose Exit to close it manually.
ru.ApplicationsFound=Сохраните изменения. Если Studio свёрнута в трей, нажмите правой кнопкой на её значок и выберите «Выйти».
en.CloseApplications=&Close these apps automatically
ru.CloseApplications=Закрыть приложения &автоматически
en.DontCloseApplications=&Leave these apps open
ru.DontCloseApplications=&Не закрывать приложения
en.WizardInstalling=Installing Skopka Studio
ru.WizardInstalling=Установка Skopka Studio
en.InstallingLabel=Please keep this window open until the installation finishes.
ru.InstallingLabel=Дождитесь завершения установки.
en.FinishedHeadingLabel=Installation complete
ru.FinishedHeadingLabel=Установка завершена
en.FinishedLabel=You can open Skopka Studio from the Start menu.
ru.FinishedLabel=Открыть Skopka Studio можно из меню «Пуск».
en.FinishedLabelNoIcons=Skopka Studio is ready to use.
ru.FinishedLabelNoIcons=Skopka Studio готова к работе.
en.ClickFinish=
ru.ClickFinish=

[CustomMessages]
en.Stage1=Options
ru.Stage1=Параметры
en.Stage2=Review
ru.Stage2=Проверка
en.Stage3=Installation
ru.Stage3=Установка
en.Stage4=Finish
ru.Stage4=Завершение
en.InUse=Apps using files
ru.InUse=Открытые приложения
en.InUseHint=These apps are using files that Studio needs to update.
ru.InUseHint=Эти приложения используют файлы, которые нужно обновить.

[Code]
var
  StageImage, ReadyCard, AppsCard: TBitmapImage;
  ProgressValue: TNewStaticText;
  Ink, Muted, Accent, Tint, CanvasColor, Surface: TColor;
  Margin: Integer;

procedure StyleLabel(L: TNewStaticText; Size: Integer; Color: TColor; Strong: Boolean);
begin
  L.StyleElements := L.StyleElements - [seFont];
  L.Font.Color := Color;
  if Strong then L.Font.Name := 'Segoe UI Semibold';
  L.Font.Size := Size;
end;

// The rail is decorative. Keep native controls for keyboard and focus behavior.
procedure DrawStages(Stage: Integer);
var
  B: TBitmap;
  C: TCanvas;
  I, X, Y, R: Integer;
  S: String;
begin
  B := TBitmap.Create;
  try
    B.Width := StageImage.Width;
    B.Height := StageImage.Height;
    C := B.Canvas;
    C.Brush.Color := CanvasColor;
    C.Pen.Color := CanvasColor;
    C.Rectangle(0, 0, B.Width, B.Height);
    C.Font.Name := 'Segoe UI Semibold';
    C.Font.Height := -ScaleY(21);
    C.Font.Color := Ink;
    C.TextOut(ScaleX(24), 0, 'Skopka Studio');
    C.Font.Name := 'Segoe UI';
    C.Font.Height := -ScaleY(14);
    C.Font.Color := Muted;
    C.TextOut(ScaleX(25), ScaleY(31), '{#ProductVersion}  ·  {#Architecture}');
    X := ScaleX(38);
    R := ScaleY(13);
    for I := 1 to 4 do begin
      Y := ScaleY(101 + (I-1)*50);
      C.Pen.Width := 1;
      if I = Stage then begin
        C.Pen.Color := Tint;
        C.Brush.Color := Tint;
        C.RoundRect(ScaleX(14), Y-ScaleY(21), B.Width-ScaleX(14), Y+ScaleY(21), ScaleX(16), ScaleY(16));
      end;
      if I <= Stage then C.Pen.Color := Accent else C.Pen.Color := Muted;
      if I <= Stage then C.Brush.Color := Accent else C.Brush.Color := CanvasColor;
      C.Ellipse(X-R, Y-R, X+R+1, Y+R+1);
      C.Font.Name := 'Segoe UI Semibold';
      C.Font.Height := -ScaleY(14);
      if I < Stage then begin
        C.Pen.Color := CanvasColor;
        C.Pen.Width := ScaleX(2);
        C.MoveTo(X-ScaleX(6), Y);
        C.LineTo(X-ScaleX(2), Y+ScaleY(4));
        C.LineTo(X+ScaleX(6), Y-ScaleY(4));
      end else begin
        if I = Stage then C.Font.Color := CanvasColor else C.Font.Color := Muted;
        S := IntToStr(I);
        C.TextOut(X-C.TextWidth(S) div 2, Y-C.TextHeight(S) div 2, S);
      end;
      if I = Stage then begin
        C.Brush.Color := Tint;
        C.Font.Color := Accent;
      end else begin
        C.Brush.Color := CanvasColor;
        C.Font.Color := Muted;
        C.Font.Name := 'Segoe UI';
      end;
      C.Font.Height := -ScaleY(16);
      S := CustomMessage('Stage' + IntToStr(I));
      C.TextOut(ScaleX(65), Y-C.TextHeight(S) div 2, S);
    end;
    StageImage.Bitmap := B;
  finally
    B.Free;
  end;
end;

procedure SetAction(B: TNewButton; Offset, W: Integer);
begin
  B.Font.Size := 10;
  B.SetBounds(WizardForm.ClientWidth-Margin-ScaleX(Offset+W),
    WizardForm.ClientHeight-ScaleY(60), ScaleX(W), ScaleY(36));
end;

function Card(Host: TWinControl; X, Y, W, H: Integer; Fill: TColor): TBitmapImage;
begin
  Result := TBitmapImage.Create(WizardForm);
  Result.Parent := Host;
  Result.SetBounds(X, Y, W, H);
  Result.Stretch := True;
  Result.Bitmap.Width := W;
  Result.Bitmap.Height := H;
  with Result.Bitmap.Canvas do begin
    Brush.Color := Surface;
    Pen.Color := Surface;
    Rectangle(0, 0, W, H);
    Brush.Color := Fill;
    Pen.Color := Fill;
    RoundRect(0, 0, W, H, ScaleX(16), ScaleY(16));
  end;
  Result.SendToBack;
end;

procedure StyleChoices(List: TNewCheckListBox);
begin
  List.StyleElements := [];
  List.BorderStyle := bsNone;
  List.MinItemHeight := ScaleY(36);
  List.Font.Size := 11;
  List.Font.Color := Ink;
  List.Color := CanvasColor;
end;

// Use the wrapped line count of the actual control. A short list needs no
// scroll bar, but longer paths and lists must remain fully accessible.
procedure LayoutSummary(Box: TNewMemo; Background: TBitmapImage; Y, MaxHeight: Integer; Fill: TColor);
var
  Lines, Needed, Pad: Integer;
begin
  Pad := ScaleX(16);
  Box.StyleElements := [];
  Box.BorderStyle := bsNone;
  Box.Color := Fill;
  Box.Font.Color := Ink;
  Box.Font.Size := 11;
  Box.WordWrap := True;
  Box.ScrollBars := ssNone;
  if MaxHeight < 2*Pad+ScaleY(22) then MaxHeight := 2*Pad+ScaleY(22);
  Box.SetBounds(Pad, Y+Pad, Background.Width-2*Pad, MaxHeight-2*Pad);
  Lines := SendMessage(Box.Handle, $BA, 0, 0); // EM_GETLINECOUNT
  Needed := Lines * ScaleY(22);
  if Needed > Box.Height then Box.ScrollBars := ssVertical
  else Box.Height := Needed;
  Background.Top := Y;
  Background.Height := Box.Height+2*Pad;
  Background.Visible := True;
end;

procedure InitializeWizard;
var
  Rail, W, H: Integer;
begin
  if HighContrastActive or WizardSilent then Exit;
  if IsDarkInstallMode then begin
    CanvasColor := $201A14; Surface := $2C241C; Tint := $383D24;
    Ink := $F2F4EE; Muted := $B9BEAE; Accent := $BFDF80;
  end else begin
    CanvasColor := $F5F6F4; Surface := $FFFFFF; Tint := $E9F2DD;
    Ink := $1F2516; Muted := $5D6652; Accent := $4E6511;
  end;
  Margin := ScaleX(32);
  Rail := ScaleX(208);
  with WizardForm do begin
    OuterNotebook.Align := alNone;
    OuterNotebook.SetBounds(Rail, 0, ClientWidth-Rail, ClientHeight-ScaleY(80));
    WizardBitmapImage.Parent := WizardForm;
    WizardBitmapImage.Stretch := True;
    WizardBitmapImage.SetBounds(0, 0, Rail, ClientHeight);
    WizardBitmapImage2.Visible := False;
    WizardSmallBitmapImage.Visible := False;
    StageImage := TBitmapImage.Create(WizardForm);
    StageImage.Parent := WizardForm;
    StageImage.SetBounds(0, ScaleY(82), Rail, ScaleY(280));
    W := OuterNotebook.Width-2*Margin;
    H := OuterNotebook.Height;
    MainPanel.Height := ScaleY(118);
    PageNameLabel.SetBounds(Margin, ScaleY(29), W, ScaleY(38));
    StyleLabel(PageNameLabel, 18, Ink, True);
    PageDescriptionLabel.SetBounds(Margin, ScaleY(75), W, ScaleY(42));
    StyleLabel(PageDescriptionLabel, 10, Muted, False);
    InnerNotebook.SetBounds(Margin, ScaleY(124), W, H-ScaleY(124));
    SelectDirBitmapImage.Visible := False;
    SelectDirLabel.Visible := False;
    SelectDirBrowseLabel.Visible := False;
    DirEdit.SetBounds(0, ScaleY(10), W-ScaleX(114), ScaleY(32));
    DirBrowseButton.SetBounds(W-ScaleX(102), ScaleY(6), ScaleX(102), ScaleY(34));
    StyleLabel(DiskSpaceLabel, 10, Muted, False);
    DiskSpaceLabel.Top := ScaleY(62);
    SelectTasksLabel.Visible := False;
    StyleChoices(TasksList);
    Card(SelectTasksPage, 0, 0, W, ScaleY(64), CanvasColor);
    TasksList.SetBounds(ScaleX(14), ScaleY(14), W-ScaleX(28), ScaleY(36));
    ReadyLabel.Visible := False;
    ReadyCard := Card(ReadyPage, 0, 0, W, ScaleY(120), CanvasColor);
    AppsCard := Card(PreparingPage, 0, 0, W, ScaleY(60), Tint);
    AppsCard.Visible := False;
    PreparingYesRadio.Font.Size := 11;
    PreparingNoRadio.Font.Size := 11;
    StyleLabel(StatusLabel, 11, Accent, True);
    StyleLabel(FilenameLabel, 10, Muted, False);
    StatusLabel.SetBounds(0, ScaleY(14), W-ScaleX(70), ScaleY(26));
    ProgressValue := TNewStaticText.Create(WizardForm);
    ProgressValue.Parent := InstallingPage;
    ProgressValue.AutoSize := False;
    ProgressValue.Alignment := taRightJustify;
    ProgressValue.SetBounds(W-ScaleX(68), ScaleY(14), ScaleX(68), ScaleY(26));
    StyleLabel(ProgressValue, 11, Accent, True);
    ProgressGauge.SetBounds(0, ScaleY(55), W, ScaleY(12));
    FilenameLabel.SetBounds(0, ScaleY(84), W, ScaleY(44));
    StyleLabel(FinishedHeadingLabel, 18, Accent, True);
    StyleLabel(FinishedLabel, 10, Muted, False);
    StyleChoices(RunList);
    SetAction(BackButton, 232, 100);
    SetAction(NextButton, 108, 114);
    SetAction(CancelButton, 0, 98);
    NextButton.Font.Name := 'Segoe UI Semibold';
  end;
end;

procedure CurInstallProgressChanged(CurProgress, MaxProgress: Integer);
begin
  if (ProgressValue <> nil) and (MaxProgress > 0) then
    ProgressValue.Caption := IntToStr(Round(100.0 * CurProgress / MaxProgress)) + '%';
end;

procedure CurPageChanged(Page: Integer);
var
  W, Y: Integer;
begin
  if StageImage = nil then Exit;
  if Page < wpReady then DrawStages(1)
  else if Page < wpInstalling then DrawStages(2)
  else if Page < wpFinished then DrawStages(3)
  else DrawStages(4);
  with WizardForm do begin
    W := InnerNotebook.Width;
    if Page = wpReady then
      LayoutSummary(ReadyMemo, ReadyCard, 0, InnerNotebook.Height, CanvasColor);
    if Page = wpPreparing then AppsCard.Visible := False;
    if (Page = wpPreparing) and PreparingYesRadio.Visible and PreparingMemo.Visible then begin
      PageNameLabel.Caption := CustomMessage('InUse');
      PageDescriptionLabel.Caption := CustomMessage('InUseHint');
      PreparingErrorBitmapImage.Visible := False;
      PreparingLabel.SetBounds(0, 0, W, ScaleY(70));
      PreparingLabel.AdjustHeight;
      Y := PreparingLabel.Height+ScaleY(20);
      LayoutSummary(PreparingMemo, AppsCard, Y, InnerNotebook.Height-Y-ScaleY(96), Tint);
      Y := Y + AppsCard.Height + ScaleY(18);
      PreparingYesRadio.SetBounds(0, Y, W, ScaleY(30));
      PreparingNoRadio.SetBounds(0, Y+ScaleY(36), W, ScaleY(30));
    end;
    if Page = wpFinished then begin
      FinishedHeadingLabel.SetBounds(Margin, ScaleY(29), W, ScaleY(38));
      FinishedHeadingLabel.AdjustHeight;
      FinishedLabel.Caption := Trim(FinishedLabel.Caption);
      FinishedLabel.SetBounds(Margin, FinishedHeadingLabel.Top+FinishedHeadingLabel.Height+ScaleY(14), W, ScaleY(68));
      FinishedLabel.AdjustHeight;
      Y := FinishedLabel.Top+FinishedLabel.Height+ScaleY(28);
      if RunList.Visible then begin
        Card(FinishedPage, Margin, Y, W, ScaleY(64), CanvasColor);
        RunList.SetBounds(Margin+ScaleX(14), Y+ScaleY(14), W-ScaleX(28), ScaleY(36));
      end;
      YesRadio.SetBounds(Margin, Y, W, ScaleY(30));
      NoRadio.SetBounds(Margin, Y+ScaleY(36), W, ScaleY(30));
    end;
  end;
end;
