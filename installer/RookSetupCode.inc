// Shared Pascal Script for RookSetup.iss (production) and RookSetupTestHarness.iss (tests).
// Must NOT create dotenv config files (Test-InstallerDoesNotCollectApiKey guard).

const
  ROOK_NATIVE_GUID = 'A38E0E8F-E06E-40D2-A6BD-7EDBC2CB1906';
  ROOK_COMPANION_GUID = 'B7E4A8C9-1F62-4C7E-9A2B-5D4E8F1C3A7B';
  ROOK_LEGACY_180_APPID_KEY = '{E9A3F2B1-4C5D-6E7F-8A9B-0C1D2E3F4A5B}_is1';
  ROOK_V2_APPID = '{D4F7B8E2-9C1A-4E6B-8D3F-2A5C7E9B1D4F}';
  ROOK_V2_APPID_KEY = '{D4F7B8E2-9C1A-4E6B-8D3F-2A5C7E9B1D4F}_is1';
  MOVEFILE_REPLACE_EXISTING = $1;
  MOVEFILE_WRITE_THROUGH = $8;
  ROOK_FILE_ATTRIBUTE_NORMAL = $80;
  ROOK_FILE_ATTRIBUTE_REPARSE_POINT = $0400;
  ROOK_INVALID_FILE_ATTRIBUTES = $FFFFFFFF;

type
  TSystemTime = record
    wYear: Word;
    wMonth: Word;
    wDayOfWeek: Word;
    wDay: Word;
    wHour: Word;
    wMinute: Word;
    wSecond: Word;
    wMilliseconds: Word;
  end;

  TTargetOwnership = record
    Installed: Boolean;
    DeclinedByUser: Boolean;
    Selected: Boolean;
    ActiveVersion: String;
    InstalledPath: String;
  end;

  TOwnershipFile = record
    SchemaVersion: Integer;
    AppId: String;
    AppVersion: String;
    UpdatedUtc: String;
    Rhino8: TTargetOwnership;
    Rhino9: TTargetOwnership;
    GhMedia: TTargetOwnership;
  end;

  TRegSnapshotValue = record
    RelSubkey: String;
    Name: String;
    Kind: Integer;
    StrVal: String;
    DWordVal: Cardinal;
    BinVal: AnsiString;
  end;

  TPluginRegSnapshot = record
    Exists: Boolean;
    BaseKey: String;
    Subkeys: TArrayOfString;
    Values: array of TRegSnapshotValue;
  end;

  TAppEntryBackup = record
    RelPath: String;
    IsDir: Boolean;
    HadPrior: Boolean;
  end;

  TClientFileBackup = record
    LivePath: String;
    BackupPath: String;
    HadPrior: Boolean;
  end;

var
  PrimeIncomingDir: String;
  PythonPath: String;
  PythonDetected: Boolean;
  RookPreflightHelperPath: String;
  RookPreflightSummaryPath: String;
  RookPreflightInnoSummaryPath: String;
  RookPreflightLogRoot: String;
  RookPreflightResweepEnabled: Boolean;
  RookPreflightLastSweepTick: Cardinal;
  FinalizingRookPage: TOutputMarqueeProgressWizardPage;

  // Transaction state
  TxGuid: String;
  InstallStarted: Boolean;
  Committed: Boolean;
  PostInstallFatalError: Boolean;
  HasCliComponents: Boolean;
  HasCliType: Boolean;
  UserTouchedComponents: Boolean;
  LastEvaluatedAppDir: String;
  PrevComponentsListOnClickCheck: TNotifyEvent;
  PrevTypesComboOnChange: TNotifyEvent;

  // Snapshot state for atomic commit & full rollback
  TxNeedR8: Boolean;
  TxNeedR9: Boolean;
  TxNeedGhM: Boolean;
  TxNeedPost: Boolean;
  TxNeedMcp: Boolean;
  TxNeedChirp: Boolean;
  TxNeedKnowledge: Boolean;
  TxNeedClaude: Boolean;
  TxNeedCodex: Boolean;
  TxNeedAntigravity: Boolean;
  TxAgPluginLiveDir: String;
  TxAgPluginExistedPrior: Boolean;
  TxAgPluginManagedPrior: Boolean;
  TxAgCreatedGeminiDir: Boolean;
  TxAgCreatedGeminiConfigDir: Boolean;
  TxAgCreatedGeminiPluginsDir: Boolean;
  MovedPriorPythonDir: Boolean;
  TxAppDir: String;
  TxLocalRookRoot: String;
  TxAppBackupDir: String;
  TxLocalBackupDir: String;
  HadPriorOwnership: Boolean;
  OwnershipBackupPath: String;
  HadPriorPrimePointer: Boolean;
  PrimePointerBackupPath: String;
  HadPriorR9Manifest: Boolean;
  R9ManifestBackupPath: String;
  HadPriorRookVenv: Boolean;
  HadPriorChirpVenv: Boolean;
  HadPriorInstallState: Boolean;
  HadPriorSummary: Boolean;
  HadPriorV2UninstallKey: Boolean;
  PriorV2UninstallSnap: TPluginRegSnapshot;
  PriorV2UninsStem: String;
  PriorUninsExes: TArrayOfString;
  R8NativeSnap: TPluginRegSnapshot;
  R8CompanionSnap: TPluginRegSnapshot;
  R9NativeSnap: TPluginRegSnapshot;
  R9CompanionSnap: TPluginRegSnapshot;
  AppEntryBackups: array of TAppEntryBackup;
  LocalEntryBackups: array of TAppEntryBackup;
  ClientFileBackups: array of TClientFileBackup;
  RetiredSkillBackups: array of TClientFileBackup;
  CuratedSkillBackups: array of TClientFileBackup;
  R8Swapped: Boolean;
  R9Swapped: Boolean;
  GhMSwapped: Boolean;
  R8HadPriorLive: Boolean;
  R9HadPriorLive: Boolean;
  GhMHadPriorLive: Boolean;
  HadPriorPythonDir: Boolean;
  PythonDirBackupPath: String;

function GetTickCount: Cardinal; external 'GetTickCount@kernel32.dll stdcall';
function CoCreateGuid(var Guid: TGUID): Integer;
  external 'CoCreateGuid@ole32.dll stdcall';
function MoveFileExW(lpExistingFileName, lpNewFileName: String; dwFlags: Cardinal): Boolean;
  external 'MoveFileExW@kernel32.dll stdcall';
procedure GetSystemTime(var lpSystemTime: TSystemTime);
  external 'GetSystemTime@kernel32.dll stdcall';
function SetFileAttributesW(lpFileName: String; dwFileAttributes: Cardinal): Boolean;
  external 'SetFileAttributesW@kernel32.dll stdcall';
function GetFileAttributesW(lpFileName: String): Cardinal;
  external 'GetFileAttributesW@kernel32.dll stdcall';

// ---------------------------------------------------------------------------
// Path & Registry Root Abstractions (production vs test-only harness)
// ---------------------------------------------------------------------------

function GetAppVersionStr(): String;
begin
  Result := '{#MyAppVersion}';
end;

#ifdef ROOK_TEST_HARNESS
function GetRookUserAppData(): String;
begin
  Result := GetEnv('ROOK_TEST_APPDATA');
  if Result = '' then
    Result := ExpandConstant('{userappdata}');
  Result := RemoveBackslashUnlessRoot(ExpandFileName(Result));
end;

function GetRookLocalAppData(): String;
begin
  Result := GetEnv('ROOK_TEST_LOCALAPPDATA');
  if Result = '' then
    Result := ExpandConstant('{localappdata}');
  Result := RemoveBackslashUnlessRoot(ExpandFileName(Result));
end;

function GetRookCommonPf64(): String;
begin
  Result := GetEnv('ROOK_TEST_PF64');
  if Result = '' then
    Result := ExpandConstant('{commonpf64}');
  Result := RemoveBackslashUnlessRoot(ExpandFileName(Result));
end;

function GetRookUserProfile(): String;
begin
  Result := GetEnv('ROOK_TEST_USERPROFILE');
  if Result = '' then
    Result := ExpandConstant('{%USERPROFILE}');
  Result := RemoveBackslashUnlessRoot(ExpandFileName(Result));
end;

function GetRookHkcuRhinoRoot(): String;
var
  S: String;
begin
  S := GetEnv('ROOK_TEST_HKCU_RHINO_ROOT');
  if S <> '' then
    Result := S
  else
    Result := 'Software\McNeel\Rhinoceros';
end;

function GetRookHklmRhinoRoot(): String;
var
  S: String;
begin
  S := GetEnv('ROOK_TEST_HKLM_RHINO_ROOT');
  if S <> '' then
    Result := S
  else
    Result := 'SOFTWARE\McNeel\Rhinoceros';
end;

function GetRookHklmRootKey(): Integer;
var
  S: String;
begin
  S := GetEnv('ROOK_TEST_HKLM_USE_HKCU');
  if S = '1' then
    Result := HKCU
  else
    Result := HKLM64;
end;

function GetRookHkcuUninstallRoot(): String;
var
  S: String;
begin
  S := GetEnv('ROOK_TEST_HKCU_UNINSTALL_ROOT');
  if S <> '' then
    Result := S
  else
    Result := 'Software\Microsoft\Windows\CurrentVersion\Uninstall';
end;

function GetRookTestFault(): String;
begin
  Result := Lowercase(Trim(GetEnv('ROOK_TEST_FAULT')));
end;

function GetRookTestFakeProcesses(): String;
begin
  Result := Lowercase(Trim(GetEnv('ROOK_TEST_RUNNING_PROCESSES')));
end;
#else
function GetRookUserAppData(): String;
begin
  Result := RemoveBackslashUnlessRoot(ExpandFileName(ExpandConstant('{userappdata}')));
end;

function GetRookLocalAppData(): String;
begin
  Result := RemoveBackslashUnlessRoot(ExpandFileName(ExpandConstant('{localappdata}')));
end;

function GetRookCommonPf64(): String;
begin
  Result := RemoveBackslashUnlessRoot(ExpandFileName(ExpandConstant('{commonpf64}')));
end;

function GetRookUserProfile(): String;
begin
  Result := RemoveBackslashUnlessRoot(ExpandFileName(ExpandConstant('{%USERPROFILE}')));
end;

function GetRookHkcuRhinoRoot(): String;
begin
  Result := 'Software\McNeel\Rhinoceros';
end;

function GetRookHklmRhinoRoot(): String;
begin
  Result := 'SOFTWARE\McNeel\Rhinoceros';
end;

function GetRookHklmRootKey(): Integer;
begin
  Result := HKLM64;
end;

function GetRookHkcuUninstallRoot(): String;
begin
  Result := 'Software\Microsoft\Windows\CurrentVersion\Uninstall';
end;
#endif

function GetLocalRookRoot(): String;
begin
  Result := GetRookLocalAppData() + '\Rook';
end;

function GetBundledPythonExe(): String;
begin
#ifdef ROOK_TEST_HARNESS
  Result := GetLocalRookRoot() + '\python\cpython-3.11.9\python.exe';
#else
  Result := ExpandConstant('{localappdata}\Rook\python\cpython-3.11.9\python.exe');
#endif
end;

function GetR8LiveDir(): String;
begin
  Result := GetRookUserAppData() + '\McNeel\Rhinoceros\8.0\Plug-ins\RookNative';
end;

function GetR8StageRoot(): String;
begin
  Result := GetRookUserAppData() + '\McNeel\Rhinoceros\8.0\Plug-ins\.rook-stage';
end;

function GetR8StageDir(): String;
begin
  Result := GetR8StageRoot() + '\RookNative';
end;

function GetR8RollbackDir(): String;
begin
  Result := GetRookUserAppData() + '\McNeel\Rhinoceros\8.0\Plug-ins\.rook-rollback-RookNative-' + TxGuid;
end;

function GetR9PkgBase(): String;
begin
  Result := GetRookUserAppData() + '\McNeel\Rhinoceros\packages\9.0\Rook';
end;

function GetR9StageRoot(): String;
begin
  Result := GetRookUserAppData() + '\McNeel\Rhinoceros\packages\9.0\.rook-stage';
end;

function GetR9StageDir(): String;
begin
  Result := GetR9StageRoot() + '\' + GetAppVersionStr();
end;

function GetR9LiveDir(): String;
begin
  Result := GetR9PkgBase() + '\' + GetAppVersionStr();
end;

function GetR9RollbackDir(): String;
begin
  Result := GetRookUserAppData() + '\McNeel\Rhinoceros\packages\9.0\.rook-rollback-' + GetAppVersionStr() + '-' + TxGuid;
end;

function GetGhMLiveDir(): String;
begin
  Result := GetRookUserAppData() + '\Grasshopper\Libraries\Rook.GhMedia';
end;

function GetGhMStageRoot(): String;
begin
  Result := GetRookUserAppData() + '\Grasshopper\Libraries\.rook-stage';
end;

function GetGhMStageDir(): String;
begin
  Result := GetGhMStageRoot() + '\Rook.GhMedia';
end;

function GetGhMRollbackDir(): String;
begin
  Result := GetRookUserAppData() + '\Grasshopper\Libraries\.rook-rollback-Rook.GhMedia-' + TxGuid;
end;

// ---------------------------------------------------------------------------
// String, Path & Atomic File Helpers
// ---------------------------------------------------------------------------

function NewGuidNoBraces(): String;
var
  Guid: TGUID;
begin
  OleCheck(CoCreateGuid(Guid));
  Result := Lowercase(Format('%.8x-%.4x-%.4x-%.2x%.2x-%.2x%.2x%.2x%.2x%.2x%.2x', [
    Guid.D1, Guid.D2, Guid.D3,
    Guid.D4[0], Guid.D4[1], Guid.D4[2], Guid.D4[3],
    Guid.D4[4], Guid.D4[5], Guid.D4[6], Guid.D4[7]]));
end;

function Pad2(N: Word): String;
begin
  if N < 10 then
    Result := '0' + IntToStr(N)
  else
    Result := IntToStr(N);
end;

function Pad4(N: Word): String;
begin
  Result := IntToStr(N);
  while Length(Result) < 4 do
    Result := '0' + Result;
end;

function GetUtcIsoTimestamp(): String;
var
  ST: TSystemTime;
begin
  GetSystemTime(ST);
  Result :=
    Pad4(ST.wYear) + '-' + Pad2(ST.wMonth) + '-' + Pad2(ST.wDay) + 'T' +
    Pad2(ST.wHour) + ':' + Pad2(ST.wMinute) + ':' + Pad2(ST.wSecond) + 'Z';
end;

function StripSurroundingQuotes(const S: String): String;
begin
  Result := Trim(S);
  if (Length(Result) >= 2) and (Result[1] = '"') and (Result[Length(Result)] = '"') then
    Result := Trim(Copy(Result, 2, Length(Result) - 2));
end;

function NormalizeWinSlashes(const S: String): String;
begin
  Result := S;
  StringChangeEx(Result, '/', '\', True);
end;

function IsRootedWindowsPath(const S: String): Boolean;
var
  P: String;
begin
  Result := False;
  P := NormalizeWinSlashes(StripSurroundingQuotes(S));
  if Length(P) >= 3 then
  begin
    if (((P[1] >= 'A') and (P[1] <= 'Z')) or ((P[1] >= 'a') and (P[1] <= 'z'))) and (P[2] = ':') and (P[3] = '\') then
      Result := True
    else if (P[1] = '\') and (P[2] = '\') then
      Result := True;
  end;
end;

function CanonicalizeWinPath(const RawPath: String; var OutPath: String): Boolean;
var
  P: String;
begin
  Result := False;
  OutPath := '';
  P := NormalizeWinSlashes(StripSurroundingQuotes(RawPath));
  if not IsRootedWindowsPath(P) then
    Exit;
  OutPath := RemoveBackslashUnlessRoot(ExpandFileName(P));
  Result := OutPath <> '';
end;

function StartsWithPathPrefix(const Candidate, PrefixDir: String): Boolean;
var
  CandNorm, PrefNorm: String;
begin
  Result := False;
  if not CanonicalizeWinPath(Candidate, CandNorm) then
    Exit;
  if not CanonicalizeWinPath(PrefixDir, PrefNorm) then
    Exit;
  PrefNorm := AddBackslash(PrefNorm);
  Result := Pos(Lowercase(PrefNorm), Lowercase(CandNorm)) = 1;
end;

function EndsWithPluginBinaryName(const NormPath: String): Boolean;
var
  BaseName: String;
begin
  BaseName := Lowercase(ExtractFileName(NormPath));
  Result := (BaseName = 'rooknative.rhp') or (BaseName = 'rook.rhp');
end;

function ParseExePathFromUninstallString(const RawStr: String): String;
var
  S, FirstPart: String;
  Idx: Integer;
begin
  Result := '';
  S := Trim(RawStr);
  if S = '' then
    Exit;
  if S[1] = '"' then
  begin
    Delete(S, 1, 1);
    Idx := Pos('"', S);
    if Idx > 1 then
      FirstPart := Copy(S, 1, Idx - 1)
    else
      FirstPart := S;
  end
  else
  begin
    if FileExists(S) then
      FirstPart := S
    else
    begin
      Idx := Pos(' ', S);
      if Idx > 1 then
        FirstPart := Copy(S, 1, Idx - 1)
      else
        FirstPart := S;
    end;
  end;
  CanonicalizeWinPath(FirstPart, Result);
end;

function MoveSameVolumeWithRetry(const Src, Dst: String): Boolean;
var
  S, D: String;
  Attempt: Integer;
begin
  Result := False;
  if not CanonicalizeWinPath(Src, S) then
    Exit;
  if not CanonicalizeWinPath(Dst, D) then
    Exit;
  if (not FileExists(S)) and (not DirExists(S)) then
    Exit;
  if FileExists(D) and (not DirExists(D)) then
  begin
    SetFileAttributesW(D, ROOK_FILE_ATTRIBUTE_NORMAL);
    DeleteFile(D);
  end;
  if not ForceDirectories(ExtractFileDir(D)) then
    Exit;
  for Attempt := 1 to 10 do
  begin
    if MoveFileExW(S, D, 0) then
    begin
      Result := True;
      Exit;
    end;
    Sleep(150);
  end;
end;

function MoveFileReplaceAtomic(const Src, Dst: String): Boolean;
var
  S, D: String;
  Attempt: Integer;
begin
  Result := False;
  if not CanonicalizeWinPath(Src, S) then
    Exit;
  if not CanonicalizeWinPath(Dst, D) then
    Exit;
  if not ForceDirectories(ExtractFileDir(D)) then
    Exit;
  for Attempt := 1 to 10 do
  begin
    if MoveFileExW(S, D, MOVEFILE_REPLACE_EXISTING or MOVEFILE_WRITE_THROUGH) then
    begin
      Result := True;
      Exit;
    end;
    Sleep(100);
  end;
end;

function IsReparsePointPath(const TargetPath: String): Boolean;
var
  S: String;
  Attrs: Cardinal;
begin
  Result := False;
  if not CanonicalizeWinPath(TargetPath, S) then
    Exit;
  Attrs := GetFileAttributesW(S);
  if Attrs = ROOK_INVALID_FILE_ATTRIBUTES then
    Exit;
  Result := (Attrs and ROOK_FILE_ATTRIBUTE_REPARSE_POINT) <> 0;
end;

function CopyDirTree(const SrcDir, DstDir: String): Boolean;
var
  FindRec: TFindRec;
  S, D, SrcItem, DstItem: String;
begin
  Result := False;
  if not CanonicalizeWinPath(SrcDir, S) then
    Exit;
  if not CanonicalizeWinPath(DstDir, D) then
    Exit;
  if IsReparsePointPath(S) then
    Exit;
  if not DirExists(S) then
    Exit;
  if not ForceDirectories(D) then
    Exit;
  if FindFirst(S + '\*', FindRec) then
  begin
    Result := True;
    try
      repeat
        if (FindRec.Name <> '.') and (FindRec.Name <> '..') then
        begin
          if (FindRec.Attributes and ROOK_FILE_ATTRIBUTE_REPARSE_POINT) <> 0 then
          begin
            Result := False;
            Break;
          end;
          SrcItem := S + '\' + FindRec.Name;
          DstItem := D + '\' + FindRec.Name;
          if (FindRec.Attributes and FILE_ATTRIBUTE_DIRECTORY) <> 0 then
          begin
            if not CopyDirTree(SrcItem, DstItem) then
            begin
              Result := False;
              Break;
            end;
          end
          else
          begin
            if not CopyFile(SrcItem, DstItem, False) then
            begin
              Result := False;
              Break;
            end;
          end;
        end;
      until not FindNext(FindRec);
    finally
      FindClose(FindRec);
    end;
  end
  else
    Result := False;
end;

function WriteTextUtf8NoBomAtomic(const TargetPath, Content: String): Boolean;
var
  TmpPath: String;
  Lines: TArrayOfString;
begin
  Result := False;
  if not ForceDirectories(ExtractFileDir(TargetPath)) then
    Exit;
  TmpPath := TargetPath + '.tmp-' + NewGuidNoBraces();
  SetArrayLength(Lines, 1);
  Lines[0] := Content;
  if not SaveStringsToUTF8FileWithoutBOM(TmpPath, Lines, False) then
    Exit;
  if not MoveFileReplaceAtomic(TmpPath, TargetPath) then
  begin
    DeleteFile(TmpPath);
    Exit;
  end;
  Result := True;
end;

function ReadTextUtf8File(const FilePath: String; var Content: String): Boolean;
var
  RawBytes: AnsiString;
begin
  Result := False;
  Content := '';
  if not FileExists(FilePath) then
    Exit;
  if not LoadStringFromFile(FilePath, RawBytes) then
    Exit;
  Content := UTF8Decode(RawBytes);
  // Strip UTF-8 BOM if present
  if (Length(Content) >= 1) and (Ord(Content[1]) = $FEFF) then
    Delete(Content, 1, 1);
  Result := True;
end;

function SafeDeleteFile(const FilePath: String): Boolean;
begin
  Result := True;
  if FileExists(FilePath) and (not DirExists(FilePath)) then
  begin
    SetFileAttributesW(FilePath, ROOK_FILE_ATTRIBUTE_NORMAL);
    Result := DeleteFile(FilePath);
  end;
end;

function SafeDelTree(const DirPath: String): Boolean;
begin
  Result := True;
  if DirExists(DirPath) then
    Result := DelTree(DirPath, True, True, True);
end;

procedure SafeRemoveDirOrReparse(const TargetPath: String);
var
  S: String;
  Attrs: Cardinal;
begin
  if not CanonicalizeWinPath(TargetPath, S) then
    Exit;
  Attrs := GetFileAttributesW(S);
  if Attrs = ROOK_INVALID_FILE_ATTRIBUTES then
    Exit;
  if (Attrs and ROOK_FILE_ATTRIBUTE_REPARSE_POINT) <> 0 then
  begin
    if (Attrs and FILE_ATTRIBUTE_DIRECTORY) <> 0 then
      RemoveDir(S)
    else
      SafeDeleteFile(S);
    Exit;
  end;
  if DirExists(S) then
    SafeDelTree(S)
  else
    SafeDeleteFile(S);
end;

// ---------------------------------------------------------------------------
// Package Version Validation (matches doctor.py:_validate_package_version_segment)
// ---------------------------------------------------------------------------

function ValidatePackageVersionSegment(const Ver: String; var Reason: String): Boolean;
var
  I, Len: Integer;
  Ch: Char;
  Low, Head: String;
  DotPos: Integer;
begin
  Result := False;
  Reason := '';
  Len := Length(Ver);
  if (Len = 0) or (Len > 64) then
  begin
    Reason := 'Package version segment must be 1..64 characters.';
    Exit;
  end;
  if (Ver[Len] = '.') or (Ver[Len] = ' ') then
  begin
    Reason := 'Package version segment cannot end with a dot or space.';
    Exit;
  end;
  Ch := Ver[1];
  if not (((Ch >= 'A') and (Ch <= 'Z')) or ((Ch >= 'a') and (Ch <= 'z')) or ((Ch >= '0') and (Ch <= '9'))) then
  begin
    Reason := 'Package version segment must start with an ASCII letter or digit.';
    Exit;
  end;
  for I := 2 to Len do
  begin
    Ch := Ver[I];
    if not (((Ch >= 'A') and (Ch <= 'Z')) or ((Ch >= 'a') and (Ch <= 'z')) or ((Ch >= '0') and (Ch <= '9')) or
            (Ch = '.') or (Ch = '_') or (Ch = '-')) then
    begin
      Reason := 'Package version segment contains invalid characters.';
      Exit;
    end;
  end;
  Low := Lowercase(Ver);
  if (Low = 'manifest') or (Low = 'manifest.txt') or (Low = 'manifest.yml') then
  begin
    Reason := 'Package version segment cannot use reserved manifest name.';
    Exit;
  end;
  DotPos := Pos('.', Low);
  if DotPos > 0 then
    Head := Copy(Low, 1, DotPos - 1)
  else
    Head := Low;
  if (Head = 'con') or (Head = 'prn') or (Head = 'aux') or (Head = 'nul') then
  begin
    Reason := 'Package version segment cannot use a Windows reserved device name.';
    Exit;
  end;
  for I := 1 to 9 do
  begin
    if (Head = 'com' + IntToStr(I)) or (Head = 'lpt' + IntToStr(I)) then
    begin
      Reason := 'Package version segment cannot use a Windows reserved COM/LPT name.';
      Exit;
    end;
  end;
  Result := True;
end;

// ---------------------------------------------------------------------------
// Win32 FileVersion Host Detection (ignores 7.0\Install, FileMajor == Expected)
// ---------------------------------------------------------------------------

function ExeMatchesFileMajor(const ExePath: String; ExpectedMajor: Integer): Boolean;
var
  VerStr, MajorTok: String;
  DotPos, MajorVal: Integer;
begin
  Result := False;
  if (ExePath = '') or (not FileExists(ExePath)) then
    Exit;
  if not GetVersionNumbersString(ExePath, VerStr) then
    Exit;
  DotPos := Pos('.', VerStr);
  if DotPos > 1 then
    MajorTok := Copy(VerStr, 1, DotPos - 1)
  else
    MajorTok := VerStr;
  MajorVal := StrToIntDef(MajorTok, -1);
  Result := MajorVal = ExpectedMajor;
end;

function RhinoHostInstalled(const RegKeyVersion: String; ExpectedMajor: Integer): Boolean;
var
  RootKey: Integer;
  InstallSubkey, ValStr, Candidate: String;
begin
  Result := False;
  RootKey := GetRookHklmRootKey();
  InstallSubkey := GetRookHklmRhinoRoot() + '\' + RegKeyVersion + '\Install';
  if not RegKeyExists(RootKey, InstallSubkey) then
    Exit;

  if RegQueryStringValue(RootKey, InstallSubkey, 'Path', ValStr) then
  begin
    ValStr := Trim(ValStr);
    if ValStr <> '' then
    begin
      Candidate := AddBackslash(ValStr) + 'Rhino.exe';
      if ExeMatchesFileMajor(Candidate, ExpectedMajor) then
      begin
        Result := True;
        Exit;
      end;
    end;
  end;

  if RegQueryStringValue(RootKey, InstallSubkey, 'InstallPath', ValStr) then
  begin
    ValStr := Trim(ValStr);
    if ValStr <> '' then
    begin
      Candidate := AddBackslash(ValStr) + 'System\Rhino.exe';
      if ExeMatchesFileMajor(Candidate, ExpectedMajor) then
      begin
        Result := True;
        Exit;
      end;
    end;
  end;

  Candidate := AddBackslash(GetRookCommonPf64()) + 'Rhino ' + IntToStr(ExpectedMajor) + '\System\Rhino.exe';
  if ExeMatchesFileMajor(Candidate, ExpectedMajor) then
    Result := True;
end;

function Rhino8Installed(): Boolean;
begin
  Result := RhinoHostInstalled('8.0', 8);
end;

function Rhino9Installed(): Boolean;
begin
  Result := RhinoHostInstalled('9.0', 9);
end;

// ---------------------------------------------------------------------------
// Pure Pascal Script JSON Escaper, Parser & Ownership Custody v2
// ---------------------------------------------------------------------------

function JsonEscape(const S: String): String;
var
  I: Integer;
  Ch: Char;
  Code: Integer;
begin
  Result := '';
  for I := 1 to Length(S) do
  begin
    Ch := S[I];
    Code := Ord(Ch);
    if Ch = '"' then
      Result := Result + '\"'
    else if Ch = '\' then
      Result := Result + '\\'
    else if Code = 8 then
      Result := Result + '\b'
    else if Code = 12 then
      Result := Result + '\f'
    else if Code = 10 then
      Result := Result + '\n'
    else if Code = 13 then
      Result := Result + '\r'
    else if Code = 9 then
      Result := Result + '\t'
    else if Code < 32 then
      Result := Result + Format('\u%.4x', [Code])
    else
      Result := Result + Ch;
  end;
end;

function BoolToJson(B: Boolean): String;
begin
  if B then
    Result := 'true'
  else
    Result := 'false';
end;

procedure JsonSkipWs(const S: String; var P: Integer);
begin
  while (P <= Length(S)) and ((S[P] = ' ') or (S[P] = #9) or (S[P] = #10) or (S[P] = #13)) do
    P := P + 1;
end;

function HexDigitVal(Ch: Char): Integer;
begin
  if (Ch >= '0') and (Ch <= '9') then Result := Ord(Ch) - Ord('0')
  else if (Ch >= 'a') and (Ch <= 'f') then Result := 10 + Ord(Ch) - Ord('a')
  else if (Ch >= 'A') and (Ch <= 'F') then Result := 10 + Ord(Ch) - Ord('A')
  else Result := -1;
end;

function JsonReadString(const S: String; var P: Integer; var OutStr: String): Boolean;
var
  Ch: Char;
  H1, H2, H3, H4, Code: Integer;
begin
  Result := False;
  OutStr := '';
  JsonSkipWs(S, P);
  if (P > Length(S)) or (S[P] <> '"') then
    Exit;
  P := P + 1;
  while P <= Length(S) do
  begin
    Ch := S[P];
    if Ch = '"' then
    begin
      P := P + 1;
      Result := True;
      Exit;
    end;
    if Ch = '\' then
    begin
      P := P + 1;
      if P > Length(S) then Exit;
      Ch := S[P];
      if (Ch = '"') or (Ch = '\') or (Ch = '/') then OutStr := OutStr + Ch
      else if Ch = 'b' then OutStr := OutStr + #8
      else if Ch = 'f' then OutStr := OutStr + #12
      else if Ch = 'n' then OutStr := OutStr + #10
      else if Ch = 'r' then OutStr := OutStr + #13
      else if Ch = 't' then OutStr := OutStr + #9
      else if Ch = 'u' then
      begin
        if P + 4 > Length(S) then Exit;
        H1 := HexDigitVal(S[P + 1]);
        H2 := HexDigitVal(S[P + 2]);
        H3 := HexDigitVal(S[P + 3]);
        H4 := HexDigitVal(S[P + 4]);
        if (H1 < 0) or (H2 < 0) or (H3 < 0) or (H4 < 0) then Exit;
        Code := (H1 * 4096) + (H2 * 256) + (H3 * 16) + H4;
        OutStr := OutStr + Chr(Code);
        P := P + 4;
      end
      else
        Exit;
      P := P + 1;
    end
    else
    begin
      OutStr := OutStr + Ch;
      P := P + 1;
    end;
  end;
end;

function JsonReadBool(const S: String; var P: Integer; var OutBool: Boolean): Boolean;
begin
  Result := False;
  JsonSkipWs(S, P);
  if Copy(S, P, 4) = 'true' then
  begin
    OutBool := True;
    P := P + 4;
    Result := True;
  end
  else if Copy(S, P, 5) = 'false' then
  begin
    OutBool := False;
    P := P + 5;
    Result := True;
  end;
end;

function JsonReadInt(const S: String; var P: Integer; var OutInt: Integer): Boolean;
var
  StartP: Integer;
  Tok: String;
begin
  Result := False;
  JsonSkipWs(S, P);
  StartP := P;
  if (P <= Length(S)) and (S[P] = '-') then
    P := P + 1;
  while (P <= Length(S)) and (S[P] >= '0') and (S[P] <= '9') do
    P := P + 1;
  if P = StartP then
    Exit;
  Tok := Copy(S, StartP, P - StartP);
  OutInt := StrToIntDef(Tok, 0);
  Result := True;
end;

function JsonSkipValue(const S: String; var P: Integer): Boolean;
var
  DummyStr: String;
  DummyBool: Boolean;
  DummyInt: Integer;
  First: Boolean;
begin
  Result := False;
  JsonSkipWs(S, P);
  if P > Length(S) then Exit;
  if S[P] = '"' then
  begin
    Result := JsonReadString(S, P, DummyStr);
  end
  else if (S[P] = 't') or (S[P] = 'f') then
  begin
    Result := JsonReadBool(S, P, DummyBool);
  end
  else if Copy(S, P, 4) = 'null' then
  begin
    P := P + 4;
    Result := True;
  end
  else if (S[P] = '-') or ((S[P] >= '0') and (S[P] <= '9')) then
  begin
    Result := JsonReadInt(S, P, DummyInt);
    if Result and (P <= Length(S)) and ((S[P] = '.') or (S[P] = 'e') or (S[P] = 'E')) then
    begin
      while (P <= Length(S)) and (S[P] <> ',') and (S[P] <> '}') and (S[P] <> ']') and
            (S[P] <> ' ') and (S[P] <> #9) and (S[P] <> #10) and (S[P] <> #13) do
        P := P + 1;
    end;
  end
  else if S[P] = '{' then
  begin
    P := P + 1;
    First := True;
    while True do
    begin
      JsonSkipWs(S, P);
      if P > Length(S) then Exit;
      if S[P] = '}' then begin P := P + 1; Result := True; Exit; end;
      if not First then
      begin
        if S[P] <> ',' then Exit;
        P := P + 1;
      end;
      First := False;
      if not JsonReadString(S, P, DummyStr) then Exit;
      JsonSkipWs(S, P);
      if (P > Length(S)) or (S[P] <> ':') then Exit;
      P := P + 1;
      if not JsonSkipValue(S, P) then Exit;
    end;
  end
  else if S[P] = '[' then
  begin
    P := P + 1;
    First := True;
    while True do
    begin
      JsonSkipWs(S, P);
      if P > Length(S) then Exit;
      if S[P] = ']' then begin P := P + 1; Result := True; Exit; end;
      if not First then
      begin
        if S[P] <> ',' then Exit;
        P := P + 1;
      end;
      First := False;
      if not JsonSkipValue(S, P) then Exit;
    end;
  end;
end;

function JsonReadTargetObj(const S: String; var P: Integer; var T: TTargetOwnership): Boolean;
var
  Key, ValStr: String;
  ValBool, First: Boolean;
begin
  Result := False;
  T.Installed := False;
  T.DeclinedByUser := False;
  T.Selected := False;
  T.ActiveVersion := '';
  T.InstalledPath := '';
  JsonSkipWs(S, P);
  if (P > Length(S)) or (S[P] <> '{') then Exit;
  P := P + 1;
  First := True;
  while True do
  begin
    JsonSkipWs(S, P);
    if P > Length(S) then Exit;
    if S[P] = '}' then begin P := P + 1; Result := True; Exit; end;
    if not First then
    begin
      if S[P] <> ',' then Exit;
      P := P + 1;
    end;
    First := False;
    if not JsonReadString(S, P, Key) then Exit;
    JsonSkipWs(S, P);
    if (P > Length(S)) or (S[P] <> ':') then Exit;
    P := P + 1;
    if Key = 'installed' then
    begin
      if not JsonReadBool(S, P, ValBool) then Exit;
      T.Installed := ValBool;
    end
    else if Key = 'declinedByUser' then
    begin
      if not JsonReadBool(S, P, ValBool) then Exit;
      T.DeclinedByUser := ValBool;
    end
    else if Key = 'selected' then
    begin
      if not JsonReadBool(S, P, ValBool) then Exit;
      T.Selected := ValBool;
    end
    else if Key = 'activeVersion' then
    begin
      if not JsonReadString(S, P, ValStr) then Exit;
      T.ActiveVersion := ValStr;
    end
    else if Key = 'installedPath' then
    begin
      if not JsonReadString(S, P, ValStr) then Exit;
      T.InstalledPath := ValStr;
    end
    else
    begin
      if not JsonSkipValue(S, P) then Exit;
    end;
  end;
end;

function JsonReadTargetsObj(const S: String; var P: Integer; var O: TOwnershipFile): Boolean;
var
  Key: String;
  First: Boolean;
begin
  Result := False;
  JsonSkipWs(S, P);
  if (P > Length(S)) or (S[P] <> '{') then Exit;
  P := P + 1;
  First := True;
  while True do
  begin
    JsonSkipWs(S, P);
    if P > Length(S) then Exit;
    if S[P] = '}' then begin P := P + 1; Result := True; Exit; end;
    if not First then
    begin
      if S[P] <> ',' then Exit;
      P := P + 1;
    end;
    First := False;
    if not JsonReadString(S, P, Key) then Exit;
    JsonSkipWs(S, P);
    if (P > Length(S)) or (S[P] <> ':') then Exit;
    P := P + 1;
    if Key = 'rhino8' then
    begin
      if not JsonReadTargetObj(S, P, O.Rhino8) then Exit;
    end
    else if Key = 'rhino9' then
    begin
      if not JsonReadTargetObj(S, P, O.Rhino9) then Exit;
    end
    else if Key = 'ghmedia' then
    begin
      if not JsonReadTargetObj(S, P, O.GhMedia) then Exit;
    end
    else
    begin
      if not JsonSkipValue(S, P) then Exit;
    end;
  end;
end;

procedure InitEmptyOwnership(var O: TOwnershipFile);
begin
  O.SchemaVersion := 2;
  O.AppId := ROOK_V2_APPID;
  O.AppVersion := GetAppVersionStr();
  O.UpdatedUtc := '';
  O.Rhino8.Installed := False; O.Rhino8.DeclinedByUser := False; O.Rhino8.Selected := False;
  O.Rhino8.ActiveVersion := ''; O.Rhino8.InstalledPath := '';
  O.Rhino9.Installed := False; O.Rhino9.DeclinedByUser := False; O.Rhino9.Selected := False;
  O.Rhino9.ActiveVersion := ''; O.Rhino9.InstalledPath := '';
  O.GhMedia.Installed := False; O.GhMedia.DeclinedByUser := False; O.GhMedia.Selected := False;
  O.GhMedia.ActiveVersion := ''; O.GhMedia.InstalledPath := '';
end;

function LoadOwnershipFile(const FilePath: String; var O: TOwnershipFile): Boolean;
var
  Text, Key, ValStr: String;
  P, ValInt: Integer;
  First: Boolean;
begin
  Result := False;
  InitEmptyOwnership(O);
  if not ReadTextUtf8File(FilePath, Text) then
    Exit;
  P := 1;
  JsonSkipWs(Text, P);
  if (P > Length(Text)) or (Text[P] <> '{') then
    Exit;
  P := P + 1;
  First := True;
  while True do
  begin
    JsonSkipWs(Text, P);
    if P > Length(Text) then Exit;
    if Text[P] = '}' then
    begin
      Result := O.SchemaVersion = 2;
      Exit;
    end;
    if not First then
    begin
      if Text[P] <> ',' then Exit;
      P := P + 1;
    end;
    First := False;
    if not JsonReadString(Text, P, Key) then Exit;
    JsonSkipWs(Text, P);
    if (P > Length(Text)) or (Text[P] <> ':') then Exit;
    P := P + 1;
    if Key = 'schemaVersion' then
    begin
      if not JsonReadInt(Text, P, ValInt) then Exit;
      O.SchemaVersion := ValInt;
    end
    else if Key = 'appId' then
    begin
      if not JsonReadString(Text, P, ValStr) then Exit;
      O.AppId := ValStr;
    end
    else if Key = 'appVersion' then
    begin
      if not JsonReadString(Text, P, ValStr) then Exit;
      O.AppVersion := ValStr;
    end
    else if Key = 'updatedUtc' then
    begin
      if not JsonReadString(Text, P, ValStr) then Exit;
      O.UpdatedUtc := ValStr;
    end
    else if Key = 'targets' then
    begin
      if not JsonReadTargetsObj(Text, P, O) then Exit;
    end
    else
    begin
      if not JsonSkipValue(Text, P) then Exit;
    end;
  end;
end;

function FormatTargetJson(const Indent: String; const T: TTargetOwnership): String;
begin
  Result :=
    Indent + '  "installed": ' + BoolToJson(T.Installed) + ',' + #13#10 +
    Indent + '  "declinedByUser": ' + BoolToJson(T.DeclinedByUser) + ',' + #13#10 +
    Indent + '  "selected": ' + BoolToJson(T.Selected) + ',' + #13#10 +
    Indent + '  "activeVersion": "' + JsonEscape(T.ActiveVersion) + '",' + #13#10 +
    Indent + '  "installedPath": "' + JsonEscape(T.InstalledPath) + '"';
end;

function SerializeOwnershipJson(const O: TOwnershipFile): String;
begin
  Result :=
    '{' + #13#10 +
    '  "schemaVersion": 2,' + #13#10 +
    '  "appId": "' + JsonEscape(O.AppId) + '",' + #13#10 +
    '  "appVersion": "' + JsonEscape(O.AppVersion) + '",' + #13#10 +
    '  "updatedUtc": "' + JsonEscape(O.UpdatedUtc) + '",' + #13#10 +
    '  "targets": {' + #13#10 +
    '    "rhino8": {' + #13#10 +
    FormatTargetJson('    ', O.Rhino8) + #13#10 +
    '    },' + #13#10 +
    '    "rhino9": {' + #13#10 +
    FormatTargetJson('    ', O.Rhino9) + #13#10 +
    '    },' + #13#10 +
    '    "ghmedia": {' + #13#10 +
    FormatTargetJson('    ', O.GhMedia) + #13#10 +
    '    }' + #13#10 +
    '  }' + #13#10 +
    '}';
end;

// ---------------------------------------------------------------------------
// Legacy 1.8.0 Detection & Ownership Helpers
// ---------------------------------------------------------------------------

function IsLegacy180InAppDir(const AppDir: String): Boolean;
var
  LegacyKey, UninsStr, LegacyExe, NormAppDir, LegacyDir, V2Key, V2UninsStr, V2Exe: String;
begin
  Result := False;
  if not CanonicalizeWinPath(AppDir, NormAppDir) then
    Exit;
  LegacyKey := GetRookHkcuUninstallRoot() + '\' + ROOK_LEGACY_180_APPID_KEY;
  if not RegQueryStringValue(HKCU, LegacyKey, 'UninstallString', UninsStr) then
    Exit;
  LegacyExe := ParseExePathFromUninstallString(UninsStr);
  if (LegacyExe = '') or (not FileExists(LegacyExe)) then
    Exit;
  LegacyDir := RemoveBackslashUnlessRoot(ExtractFileDir(LegacyExe));
  if CompareText(LegacyDir, NormAppDir) <> 0 then
    Exit;
  V2Key := GetRookHkcuUninstallRoot() + '\' + ROOK_V2_APPID_KEY;
  if RegQueryStringValue(HKCU, V2Key, 'UninstallString', V2UninsStr) then
  begin
    V2Exe := ParseExePathFromUninstallString(V2UninsStr);
    if (V2Exe <> '') and (CompareText(LegacyExe, V2Exe) = 0) then
      Exit;
  end;
  Result := True;
end;

function IsBringfireRhino9PackageDir(const PkgDir: String): Boolean;
var
  ManifestYml: String;
begin
  Result := False;
  if FileExists(PkgDir + '\RookNative.rhp') then
  begin
    Result := True;
    Exit;
  end;
  if ReadTextUtf8File(PkgDir + '\manifest.yml', ManifestYml) then
  begin
    if Pos('bringfire', Lowercase(ManifestYml)) > 0 then
      Result := True;
  end;
end;

function IsRookOwnedPluginFileName(const HostRegVersion, RawFileName, PriorR9InstalledPath: String; HasPriorOwnership: Boolean): Boolean;
var
  NormFile, R8Prefix, R9CurrentPrefix, PriorR9Prefix, ManifestTxt, TxtVer, Reason, LegacyR9Prefix, R9LegacyPlugInsPrefix: String;
begin
  Result := False;
  if Trim(RawFileName) = '' then
  begin
    Result := True;
    Exit;
  end;
  if not CanonicalizeWinPath(RawFileName, NormFile) then
    Exit;
  if not EndsWithPluginBinaryName(NormFile) then
    Exit;

  if HostRegVersion = '8.0' then
  begin
    R8Prefix := GetR8LiveDir();
    Result := StartsWithPathPrefix(NormFile, R8Prefix);
    Exit;
  end;

  if HostRegVersion = '9.0' then
  begin
    R9CurrentPrefix := GetR9LiveDir();
    if StartsWithPathPrefix(NormFile, R9CurrentPrefix) then
    begin
      Result := True;
      Exit;
    end;
    if HasPriorOwnership and (PriorR9InstalledPath <> '') then
    begin
      PriorR9Prefix := PriorR9InstalledPath;
      if StartsWithPathPrefix(NormFile, PriorR9Prefix) then
      begin
        Result := True;
        Exit;
      end;
    end;
    if (not HasPriorOwnership) and ReadTextUtf8File(GetR9PkgBase() + '\manifest.txt', ManifestTxt) then
    begin
      TxtVer := Trim(ManifestTxt);
      if ValidatePackageVersionSegment(TxtVer, Reason) then
      begin
        LegacyR9Prefix := GetR9PkgBase() + '\' + TxtVer;
        if IsBringfireRhino9PackageDir(LegacyR9Prefix) and StartsWithPathPrefix(NormFile, LegacyR9Prefix) then
        begin
          Result := True;
          Exit;
        end;
      end;
    end;
    R8Prefix := GetR8LiveDir();
    if StartsWithPathPrefix(NormFile, R8Prefix) then
    begin
      Log('Allowing Rhino 9 takeover of Rook-owned Rhino 8 migrated plug-in registration: ' + RawFileName);
      Result := True;
      Exit;
    end;
    R9LegacyPlugInsPrefix := GetRookUserAppData() + '\McNeel\Rhinoceros\9.0\Plug-ins\RookNative';
    if StartsWithPathPrefix(NormFile, R9LegacyPlugInsPrefix) then
    begin
      Log('Allowing Rhino 9 takeover of legacy Rook Rhino 9 plug-in registration: ' + RawFileName);
      Result := True;
      Exit;
    end;
  end;
end;

function CheckHostForeignRegistration(const HostRegVersion, AppDir: String; var ConflictMsg: String): Boolean;
var
  Ownership: TOwnershipFile;
  HasPriorOwnership: Boolean;
  Guids: array[0..1] of String;
  I: Integer;
  SubKey, RawFileName: String;
begin
  Result := True;
  ConflictMsg := '';
  HasPriorOwnership := LoadOwnershipFile(RemoveBackslashUnlessRoot(AppDir) + '\install-ownership.json', Ownership);

  Guids[0] := ROOK_NATIVE_GUID;
  Guids[1] := ROOK_COMPANION_GUID;
  for I := 0 to 1 do
  begin
    SubKey := GetRookHkcuRhinoRoot() + '\' + HostRegVersion + '\Plug-Ins\' + Guids[I] + '\PlugIn';
    if RegQueryStringValue(HKCU, SubKey, 'FileName', RawFileName) then
    begin
      if Trim(RawFileName) <> '' then
      begin
        if not IsRookOwnedPluginFileName(HostRegVersion, RawFileName, Ownership.Rhino9.InstalledPath, HasPriorOwnership) then
        begin
          ConflictMsg :=
            'Cannot modify Rhino ' + HostRegVersion + ' plug-in registration for GUID ' + Guids[I] + '.' + #13#10 + #13#10 +
            'Current FileName: ' + RawFileName + #13#10 + #13#10 +
            'This GUID appears to be registered to another build (such as rook2). ' +
            'Uncheck the conflicting Rhino host or restore Rook ownership before continuing.';
          Result := False;
          Exit;
        end;
      end;
    end;
  end;
end;

// ---------------------------------------------------------------------------
// Component Selection, CLI /COMPONENTS=plugins Expansion & Repair Continuity
// ---------------------------------------------------------------------------

function SplitCsvTokens(const Raw: String): TArrayOfString;
var
  S, Tok: String;
  CommaIdx, Count: Integer;
begin
  SetArrayLength(Result, 0);
  S := Trim(Raw);
  while S <> '' do
  begin
    CommaIdx := Pos(',', S);
    if CommaIdx > 0 then
    begin
      Tok := Copy(S, 1, CommaIdx - 1);
      Delete(S, 1, CommaIdx);
    end
    else
    begin
      Tok := S;
      S := '';
    end;
    Tok := Lowercase(StripSurroundingQuotes(Tok));
    if Tok <> '' then
    begin
      Count := GetArrayLength(Result);
      SetArrayLength(Result, Count + 1);
      Result[Count] := Tok;
    end;
  end;
end;

function ParseCliSelectionFlags(var ComponentsValue, TypeValue: String): Boolean;
var
  I, EqPos: Integer;
  Arg, LowArg: String;
begin
  HasCliComponents := False;
  HasCliType := False;
  ComponentsValue := '';
  TypeValue := '';
  for I := 1 to ParamCount do
  begin
    Arg := Trim(ParamStr(I));
    LowArg := Lowercase(Arg);
    if Pos('/components=', LowArg) = 1 then
    begin
      EqPos := Pos('=', Arg);
      ComponentsValue := StripSurroundingQuotes(Copy(Arg, EqPos + 1, Length(Arg) - EqPos));
      HasCliComponents := True;
    end
    else if Pos('/type=', LowArg) = 1 then
    begin
      EqPos := Pos('=', Arg);
      TypeValue := Lowercase(StripSurroundingQuotes(Copy(Arg, EqPos + 1, Length(Arg) - EqPos)));
      if TypeValue <> 'custom' then
        HasCliType := True;
    end;
  end;
  Result := HasCliComponents or HasCliType;
end;

procedure ExpandLegacyBarePluginsCli(const ComponentsValue: String);
var
  Tokens: TArrayOfString;
  I: Integer;
  HasBarePlugins, HasSpecificModifier, R8, R9: Boolean;
begin
  Tokens := SplitCsvTokens(ComponentsValue);
  HasBarePlugins := False;
  HasSpecificModifier := False;
  for I := 0 to GetArrayLength(Tokens) - 1 do
  begin
    if Tokens[I] = 'plugins' then
      HasBarePlugins := True
    else if (Tokens[I] = 'plugins\rhino8') or (Tokens[I] = 'plugins\rhino9') or
            (Tokens[I] = '*plugins') or (Tokens[I] = '!plugins') or
            (Tokens[I] = '!plugins\rhino8') or (Tokens[I] = '!plugins\rhino9') then
      HasSpecificModifier := True;
  end;
  if (not HasBarePlugins) or HasSpecificModifier then
    Exit;

  R8 := Rhino8Installed();
  R9 := Rhino9Installed();
  if R8 and R9 then
    WizardSelectComponents('plugins\rhino8,plugins\rhino9')
  else if R8 then
    WizardSelectComponents('plugins\rhino8,!plugins\rhino9')
  else if R9 then
    WizardSelectComponents('!plugins\rhino8,plugins\rhino9')
  else
    WizardSelectComponents('plugins\rhino8,plugins\rhino9');
end;

procedure ApplyDefaultPluginSelectionForAppDir(const AppDir: String);
var
  NormAppDir, OwnershipPath: String;
  R8, R9, SelR8, SelR9, SelGhM, HasOwn, IsLegacy: Boolean;
  Ownership: TOwnershipFile;
  Spec: String;
begin
  if not CanonicalizeWinPath(AppDir, NormAppDir) then
    Exit;
  LastEvaluatedAppDir := NormAppDir;
  R8 := Rhino8Installed();
  R9 := Rhino9Installed();
  OwnershipPath := NormAppDir + '\install-ownership.json';
  HasOwn := LoadOwnershipFile(OwnershipPath, Ownership);
  if HasOwn then
  begin
    if Ownership.Rhino8.DeclinedByUser then
      SelR8 := False
    else if Ownership.Rhino8.Selected or Ownership.Rhino8.Installed then
      SelR8 := True
    else
      SelR8 := R8;

    if Ownership.Rhino9.DeclinedByUser then
      SelR9 := False
    else if Ownership.Rhino9.Selected or Ownership.Rhino9.Installed then
      SelR9 := True
    else
      SelR9 := R9;

    if Ownership.GhMedia.DeclinedByUser then
      SelGhM := False
    else if Ownership.GhMedia.Selected or Ownership.GhMedia.Installed then
      SelGhM := True
    else
      SelGhM := R8 or R9;
  end
  else
  begin
    IsLegacy := IsLegacy180InAppDir(NormAppDir);
    if IsLegacy then
      SelR8 := R8 or FileExists(GetR8LiveDir() + '\RookNative.rhp')
    else
      SelR8 := R8;
    SelR9 := R9;
    SelGhM := R8 or R9;
  end;

  Spec := '';
  if SelR8 then Spec := 'plugins\rhino8' else Spec := '!plugins\rhino8';
  if SelR9 then Spec := Spec + ',plugins\rhino9' else Spec := Spec + ',!plugins\rhino9';
  if (not SelR8) and (not SelR9) then
    Spec := Spec + ',!plugins';
  if SelGhM then Spec := Spec + ',ghmedia' else Spec := Spec + ',!ghmedia';
  WizardSelectComponents(Spec);
end;

procedure OnComponentsListClickCheck(Sender: TObject);
begin
  if PrevComponentsListOnClickCheck <> nil then
    PrevComponentsListOnClickCheck(Sender);
  UserTouchedComponents := True;
end;

procedure OnTypesComboOnChange(Sender: TObject);
begin
  if PrevTypesComboOnChange <> nil then
    PrevTypesComboOnChange(Sender);
  UserTouchedComponents := True;
end;

// ---------------------------------------------------------------------------
// Python & Post-Install Support Helpers
// ---------------------------------------------------------------------------

function ResolvePythonExe(const Candidate, ExtraArgs: String): Boolean;
var
  TmpFile: String;
  Lines: TArrayOfString;
  ResultCode: Integer;
  CmdLine: String;
begin
  Result := False;
  TmpFile := ExpandConstant('{tmp}') + '\rook_python_path.txt';

  if ExtraArgs <> '' then
    CmdLine := '/c ' + Candidate + ' ' + ExtraArgs + ' -c "import sys; print(sys.executable)" > "' + TmpFile + '"'
  else
    CmdLine := '/c ' + Candidate + ' -c "import sys; print(sys.executable)" > "' + TmpFile + '"';

  if Exec('cmd.exe', CmdLine, '', SW_HIDE, ewWaitUntilTerminated, ResultCode) then
  begin
    if (ResultCode = 0) and LoadStringsFromFile(TmpFile, Lines) then
    begin
      if (GetArrayLength(Lines) > 0) and (Lines[0] <> '') and FileExists(Lines[0]) then
      begin
        PythonPath := Lines[0];
        PythonDetected := True;
        Result := True;
      end;
    end;
  end;

  DeleteFile(TmpFile);
end;

function FindPython(): Boolean;
begin
  Result := False;
  PythonDetected := False;
  if ResolvePythonExe('python', '') then begin Result := True; Exit; end;
  if ResolvePythonExe('python3', '') then begin Result := True; Exit; end;
  if ResolvePythonExe('py', '-3') then begin Result := True; Exit; end;
end;

function PythonFound(): Boolean;
begin
  Result := PythonDetected;
end;

function GetPythonPath(Param: String): String;
begin
  Result := PythonPath;
end;

function BundledPythonFound(): Boolean;
begin
  Result := FileExists(GetBundledPythonExe());
end;

function GetChirpArgs(Param: String): String;
begin
  if WizardIsComponentSelected('chirp') then
    Result := '--chirp-dir "' + ExpandConstant('{app}') + '\chirp"'
  else
    Result := '';
end;

function GetCodexArgs(Param: String): String;
begin
  if WizardIsComponentSelected('codex') then
    Result := '--codex'
  else
    Result := '';
end;

function GetAntigravityArgs(Param: String): String;
begin
  if WizardIsComponentSelected('antigravity') then
    Result := '--antigravity'
  else
    Result := '';
end;

function GetClaudeArgs(Param: String): String;
begin
  if WizardIsComponentSelected('claude') then
    Result := '--claude'
  else
    Result := '';
end;

function GetPluginsArgs(Param: String): String;
begin
  if WizardIsComponentSelected('plugins\rhino8') or WizardIsComponentSelected('plugins\rhino9') then
    Result := '--plugins'
  else
    Result := '';
end;

function PostInstallSelected(): Boolean;
begin
  Result :=
    WizardIsComponentSelected('mcp') or
    WizardIsComponentSelected('chirp') or
    WizardIsComponentSelected('claude') or
    WizardIsComponentSelected('codex') or
    WizardIsComponentSelected('antigravity');
end;

function RunRookPreflightHelper(const Mode, ExtraArgs: String; var ResultCode: Integer): Boolean;
var
  Args: String;
begin
  Args :=
    '-NoProfile -ExecutionPolicy Bypass -File "' + RookPreflightHelperPath + '"' +
    ' -Mode ' + Mode +
    ' -RookRoot "' + GetLocalRookRoot() + '"' +
    ' -LogRoot "' + RookPreflightLogRoot + '"' +
    ' -SummaryPath "' + RookPreflightSummaryPath + '"' +
    ' -InnoSummaryPath "' + RookPreflightInnoSummaryPath + '"' +
    ' -SetupVersion "' + GetAppVersionStr() + '" ' + ExtraArgs;
  Log('Rook process preflight: powershell.exe ' + Args);
  Result := Exec('powershell.exe', Args, '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
end;

function TryGetPreflightSummaryValue(const Lines: TArrayOfString; const Key: String; var Value: String): Boolean;
var
  I: Integer;
  Prefix: String;
begin
  Result := False;
  Prefix := Key + '=';
  for I := 0 to GetArrayLength(Lines) - 1 do
  begin
    if Pos(Prefix, Lines[I]) = 1 then
    begin
      Value := Copy(Lines[I], Length(Prefix) + 1, Length(Lines[I]) - Length(Prefix));
      Result := True;
      Exit;
    end;
  end;
end;

function RookPreflightFailureMessage(ResultCode: Integer): String;
begin
  case ResultCode of
    10:
      Result := 'Rook agent servers could not be closed. Close Claude, Codex, or the listed owner apps and run Setup again.';
    20:
      Result := 'Rook Setup could not inspect running processes. See post_install.log and the setup log.';
    30, 40:
      Result := 'Rook Setup could not complete process preflight. See post_install.log and the setup log.';
  else
    Result := 'Rook Setup could not complete process preflight. See post_install.log and the setup log.';
  end;
end;

function RunRookProcessPreflight(var ErrorMessage: String): Boolean;
var
  Lines: TArrayOfString;
  ResultCode: Integer;
  ConflictsFound: String;
  MessageText: String;
begin
  Result := False;
  ErrorMessage := '';
  RookPreflightResweepEnabled := False;
  RookPreflightLastSweepTick := 0;

  ExtractTemporaryFile('rook_process_preflight.ps1');
  RookPreflightHelperPath := ExpandConstant('{tmp}\rook_process_preflight.ps1');
  RookPreflightLogRoot := GetLocalRookRoot() + '\logs';
  RookPreflightSummaryPath := RookPreflightLogRoot + '\post_install_summary.json';
  RookPreflightInnoSummaryPath := RookPreflightLogRoot + '\preflight-summary.txt';

  if not RunRookPreflightHelper('enumerate', '', ResultCode) then
  begin
    ErrorMessage := 'Rook Setup could not launch process preflight. See the setup log.';
    Exit;
  end;

  if (ResultCode <> 0) and (ResultCode <> 10) then
  begin
    ErrorMessage := RookPreflightFailureMessage(ResultCode);
    Exit;
  end;

  if not LoadStringsFromFile(RookPreflightInnoSummaryPath, Lines) then
  begin
    ErrorMessage := 'Rook Setup could not read process preflight results. See post_install.log and the setup log.';
    Exit;
  end;

  if not TryGetPreflightSummaryValue(Lines, 'conflicts_found', ConflictsFound) then
  begin
    ErrorMessage := 'Rook Setup could not read process preflight conflict status. See post_install.log and the setup log.';
    Exit;
  end;

  if CompareText(ConflictsFound, 'true') <> 0 then
  begin
    Result := True;
    Exit;
  end;

  if not TryGetPreflightSummaryValue(Lines, 'message', MessageText) then
    MessageText := 'Rook Setup found running Rook agent server(s).' + #13#10 + #13#10 +
      'Setup will close these servers to update Rook. After setup, fully quit and restart your AI apps to reconnect to Rook.';
  StringChangeEx(MessageText, '\r\n', #13#10, True);

  if not WizardSilent then
  begin
    if MsgBox(MessageText, mbConfirmation, MB_OKCANCEL) = IDCANCEL then
    begin
      RunRookPreflightHelper('record-outcome', '-Outcome cancelled', ResultCode);
      ErrorMessage := 'Rook Setup cannot continue while Rook agent servers are running.';
      Exit;
    end;
  end;

  if not RunRookPreflightHelper('close', '', ResultCode) then
  begin
    ErrorMessage := 'Rook Setup could not launch process preflight close mode. See the setup log.';
    Exit;
  end;

  if ResultCode <> 0 then
  begin
    ErrorMessage := RookPreflightFailureMessage(ResultCode);
    Exit;
  end;

  RookPreflightResweepEnabled := True;
  Result := True;
end;

procedure ShowFinalizingRookPage();
begin
  if FinalizingRookPage = nil then
  begin
    FinalizingRookPage :=
      CreateOutputMarqueeProgressPage(
        'Finalizing Rook',
        'First-time setup can take 10-12 minutes. The installer is still working.');
  end;

  FinalizingRookPage.SetText(
    'This step configures private Python, bundled wheels, MCP entries, skills, and validation.',
    '');
  FinalizingRookPage.Show;
  FinalizingRookPage.Animate;
  WizardForm.Update;
end;

procedure HideFinalizingRookPage();
begin
  if FinalizingRookPage <> nil then
    FinalizingRookPage.Hide;
end;

function GetPrimeIncomingDir(Param: String): String;
begin
  if PrimeIncomingDir = '' then
  begin
    PrimeIncomingDir := ExpandConstant('{app}\prime\.incoming\') + NewGuidNoBraces();
    if DirExists(PrimeIncomingDir) or FileExists(PrimeIncomingDir) then
      RaiseException('Prime incoming generation already exists.');
  end;
  Result := PrimeIncomingDir;
end;

function GetLocalRookRootParam(Param: String): String;
begin
  Result := GetLocalRookRoot();
end;

function GetR8StageDirParam(Param: String): String;
begin
  Result := GetR8StageDir();
end;

function GetR9StageDirParam(Param: String): String;
begin
  Result := GetR9StageDir();
end;

function GetGhMStageDirParam(Param: String): String;
begin
  Result := GetGhMStageDir();
end;

#ifdef ROOK_TEST_HARNESS
function GetDefaultAppDirParam(Param: String): String;
var
  S: String;
begin
  S := GetEnv('ROOK_TEST_APP_DIR');
  if S <> '' then
    Result := RemoveBackslashUnlessRoot(ExpandFileName(S))
  else
    Result := ExpandConstant('{tmp}\rook-test-app');
end;
#endif

function BuildPostInstallBaseArgs(): String;
begin
  Result :=
    '"' + ExpandConstant('{app}') + '\post_install.py"' +
    ' --install-dir "' + ExpandConstant('{app}') + '"' +
    ' --runtime-root "' + GetLocalRookRoot() + '"' +
    ' --mcp-server-dir "' + ExpandConstant('{app}') + '\mcp_server"';
  if WizardIsComponentSelected('chirp') then
    Result := Result + ' ' + GetChirpArgs('');
  if WizardIsComponentSelected('claude') then
    Result := Result + ' ' + GetClaudeArgs('');
  if WizardIsComponentSelected('codex') then
    Result := Result + ' ' + GetCodexArgs('');
  if WizardIsComponentSelected('antigravity') then
    Result := Result + ' ' + GetAntigravityArgs('');
  if WizardIsComponentSelected('knowledge') then
    Result := Result + ' --knowledge';
end;

function RunPostInstallSetup(): Boolean;
var
  PythonExe: String;
  Args: String;
  ResultCode: Integer;
begin
  Result := True;

  if not PostInstallSelected() then
    Exit;

#ifdef ROOK_TEST_HARNESS
  if GetEnv('ROOK_TEST_SKIP_PYTHON') = '1' then
  begin
    Log('ROOK_TEST_HARNESS: skipping real Python post_install pre-swap invocation.');
    if TxNeedR8 then
    begin
      WriteTextUtf8NoBomAtomic(GetR8StageDir() + '\RookChatService.json', '{"module":"rook.agent.chat.service_main","pythonPath":"test"}');
      WriteTextUtf8NoBomAtomic(GetR8StageDir() + '\net8.0\RookChatService.json', '{"module":"rook.agent.chat.service_main","pythonPath":"test"}');
      WriteTextUtf8NoBomAtomic(GetR8StageDir() + '\net7.0\RookChatService.json', '{"module":"rook.agent.chat.service_main","pythonPath":"test"}');
      WriteTextUtf8NoBomAtomic(GetR8StageDir() + '\net48\RookChatService.json', '{"module":"rook.agent.chat.service_main","pythonPath":"test"}');
    end;
    if TxNeedR9 then
    begin
      WriteTextUtf8NoBomAtomic(GetR9StageDir() + '\RookChatService.json', '{"module":"rook.agent.chat.service_main","pythonPath":"test"}');
      WriteTextUtf8NoBomAtomic(GetR9StageDir() + '\net8.0\RookChatService.json', '{"module":"rook.agent.chat.service_main","pythonPath":"test"}');
    end;
    if GetEnv('ROOK_TEST_SIMULATE_PRIME_PROMOTE') = '1' then
      WriteTextUtf8NoBomAtomic(ExpandConstant('{app}') + '\prime\current.json', '{"runtimeId":"simulated-new-prime"}');
    if GetEnv('ROOK_TEST_SIMULATE_STATE_MUTATION') = '1' then
    begin
      if DirExists(GetLocalRookRoot() + '\venv') and (not DirExists(TxLocalBackupDir + '\venv')) then
      begin
        ForceDirectories(TxLocalBackupDir);
        MoveSameVolumeWithRetry(GetLocalRookRoot() + '\venv', TxLocalBackupDir + '\venv');
      end;
      if DirExists(ExpandConstant('{app}') + '\chirp\.venv') and (not DirExists(ExpandConstant('{app}') + '\chirp\.venv.tx-backup-' + TxGuid)) then
        MoveSameVolumeWithRetry(ExpandConstant('{app}') + '\chirp\.venv', ExpandConstant('{app}') + '\chirp\.venv.tx-backup-' + TxGuid);
      ForceDirectories(GetLocalRookRoot() + '\venv\Scripts');
      WriteTextUtf8NoBomAtomic(GetLocalRookRoot() + '\venv\Scripts\python.exe', 'new-venv');
      ForceDirectories(GetLocalRookRoot() + '\data');
      WriteTextUtf8NoBomAtomic(GetLocalRookRoot() + '\data\install-state.json', '{"schema_version":1,"rook":{"mutated":true}}');
      ForceDirectories(ExpandConstant('{app}') + '\chirp\.venv\Scripts');
      WriteTextUtf8NoBomAtomic(ExpandConstant('{app}') + '\chirp\.venv\Scripts\python.exe', 'new-chirp-venv');
      WriteTextUtf8NoBomAtomic(GetRookUserProfile() + '\.claude.json', '{"mcpServers":{"rook":{"command":"new"}}}');
      if TxNeedClaude then
      begin
        ForceDirectories(GetRookUserAppData() + '\Claude');
        WriteTextUtf8NoBomAtomic(GetRookUserAppData() + '\Claude\claude_desktop_config.json', '{"mcpServers":{"rook":{"command":"new"}}}');
        WriteTextUtf8NoBomAtomic(GetRookUserAppData() + '\Claude\claude_desktop_config.json.bak', '{"mcpServers":{"rook":{"command":"new-bak"}}}');
      end;
      SafeRemoveDirOrReparse(GetRookUserProfile() + '\.codex\skills\design-road');
      SafeDeleteFile(GetLocalRookRoot() + '\data\client-settings\claude_user.bin');
      if TxNeedCodex then
      begin
        ForceDirectories(GetRookUserProfile() + '\.codex\skills\design-grasshopper');
        WriteTextUtf8NoBomAtomic(GetRookUserProfile() + '\.codex\skills\design-grasshopper\SKILL.md', 'new-skill');
        ForceDirectories(GetRookUserProfile() + '\.codex\skills\new-step5b-skill');
        WriteTextUtf8NoBomAtomic(GetRookUserProfile() + '\.codex\skills\new-step5b-skill\SKILL.md', 'new-added-skill');
      end;
      if TxNeedAntigravity then
      begin
        ForceDirectories(GetRookUserProfile() + '\.gemini\config');
        WriteTextUtf8NoBomAtomic(GetRookUserProfile() + '\.gemini\config\mcp_config.json', '{"mcpServers":{"other":{"command":"node"}}}');
        if (not DirExists(TxAgPluginLiveDir)) or FileExists(TxAgPluginLiveDir + '\.rook-managed.json') then
        begin
          ForceDirectories(TxAgPluginLiveDir + '\skills\design-grasshopper');
          WriteTextUtf8NoBomAtomic(TxAgPluginLiveDir + '\plugin.json', '{"name":"rook","version":"9.9.9-sim"}');
          WriteTextUtf8NoBomAtomic(TxAgPluginLiveDir + '\mcp_config.json', '{"mcpServers":{"rook":{"command":"new"}}}');
          WriteTextUtf8NoBomAtomic(TxAgPluginLiveDir + '\skills\design-grasshopper\SKILL.md', 'new-ag-skill');
          ForceDirectories(TxAgPluginLiveDir + '\skills\new-step5b-skill');
          WriteTextUtf8NoBomAtomic(TxAgPluginLiveDir + '\skills\new-step5b-skill\SKILL.md', 'new-added-skill');
          WriteTextUtf8NoBomAtomic(TxAgPluginLiveDir + '\.rook-managed.json', '{"schema_version":1,"managed_by":"rook-installer"}');
          if GetEnv('ROOK_TEST_SIMULATE_AG_SUPPRESSION') = '1' then
          begin
            SafeDeleteFile(TxAgPluginLiveDir + '\mcp_config.json');
            ForceDirectories(TxLocalRookRoot + '\logs');
            WriteTextUtf8NoBomAtomic(TxLocalRookRoot + '\logs\ag_mcp_suppressed.flag', '1');
          end;
        end;
      end;
    end;
    if GetRookTestFault() = 'fail-postinstall' then
      Result := False;
    Exit;
  end;
#endif

  PythonExe := GetBundledPythonExe();
  if not FileExists(PythonExe) then
  begin
    Log('Post-install failed: bundled private Python is missing: ' + PythonExe);
    if not WizardSilent then
      MsgBox(
        'Rook could not find its bundled private Python runtime.' + #13#10 + #13#10 +
        'Repair the installation or rebuild the installer with the staged Python runtime payload.',
        mbCriticalError, MB_OK);
    Result := False;
    Exit;
  end;

  Args := BuildPostInstallBaseArgs() + ' --tx-backup-id "' + TxGuid + '" --skip-validation';
  if WizardIsComponentSelected('mcp') then
    Args := Args + ' --prime-incoming-dir "' + GetPrimeIncomingDir('') + '"';
  if TxNeedR8 then
    Args := Args + ' --rhino8-candidate-dir "' + GetR8StageDir() + '"';
  if TxNeedR9 then
    Args := Args + ' --rhino9-candidate-dir "' + GetR9StageDir() + '" --rhino9-candidate-version "' + GetAppVersionStr() + '"';
  if TxNeedGhM then
    Args := Args + ' --ghmedia-candidate-dir "' + GetGhMStageDir() + '"';
  if (not TxNeedR8) and (not TxNeedR9) then
    Args := Args + ' --skip-chat-manifest';

  WizardForm.StatusLabel.Caption :=
    'Finalizing Rook: creating private Python environments and installing bundled wheels offline (no internet download required). This can take several minutes.';
  WizardForm.StatusLabel.Update;
  Log('Post-install: running post_install.py with private Python: ' + PythonExe);
  ShowFinalizingRookPage();
  try
    if not Exec(PythonExe, Args, '', SW_HIDE, ewWaitUntilTerminated, ResultCode) then
    begin
      Log('Post-install failed: could not launch post_install.py');
      if not WizardSilent then
        MsgBox(
          'Rook could not launch its post-install Python setup.' + #13#10 + #13#10 +
          'Close Rhino/Revit, then rerun the installer repair flow.',
          mbCriticalError, MB_OK);
      Result := False;
      Exit;
    end;
  finally
    HideFinalizingRookPage();
  end;

  if ResultCode <> 0 then
  begin
    Log('Post-install failed: post_install.py exited with code ' + IntToStr(ResultCode));
    if not WizardSilent then
      MsgBox(
        'Rook post-install finalization failed and the installation cannot be treated as complete.' + #13#10 + #13#10 +
        'This final step configures the bundled Python runtime, MCP client entries, Codex skills, and Rhino chat manifest.' + #13#10 + #13#10 +
        'Close Rhino/Revit and any Rook Python processes, then rerun the installer repair flow. ' +
        'If the failure repeats, collect the installer log before publishing this build.',
        mbCriticalError, MB_OK);
    Result := False;
    Exit;
  end;

  Log('Post-install: pre-swap setup completed via post_install.py');
end;

function RunPostInstallVerifyOnly(): Boolean;
var
  PythonExe: String;
  Args: String;
  ResultCode: Integer;
begin
  Result := True;
  if not PostInstallSelected() then
    Exit;

#ifdef ROOK_TEST_HARNESS
  if GetEnv('ROOK_TEST_SKIP_PYTHON') = '1' then
  begin
    Log('ROOK_TEST_HARNESS: skipping real Python post_install --verify-only.');
    if GetRookTestFault() = 'fail-doctor' then
      Result := False;
    Exit;
  end;
#endif

  PythonExe := GetBundledPythonExe();
  if not FileExists(PythonExe) then
  begin
    Log('Post-install verify-only failed: bundled private Python is missing: ' + PythonExe);
    Result := False;
    Exit;
  end;

  Args := BuildPostInstallBaseArgs() + ' --verify-only';
  if TxNeedR8 then Args := Args + ' --rhino8';
  if TxNeedR9 then Args := Args + ' --rhino9';
  if TxNeedGhM then Args := Args + ' --ghmedia';
  if TxNeedR8 or TxNeedR9 then
    Args := Args + ' --check-chat-manifests'
  else
    Args := Args + ' --skip-chat-manifest';

  Log('Post-install verify-only: ' + PythonExe + ' ' + Args);
  if not Exec(PythonExe, Args, '', SW_HIDE, ewWaitUntilTerminated, ResultCode) then
  begin
    Log('Post-install verify-only failed to launch.');
    Result := False;
    Exit;
  end;
  if ResultCode <> 0 then
  begin
    Log('Post-install verify-only failed with exit code ' + IntToStr(ResultCode));
    Result := False;
    Exit;
  end;
end;

procedure RunPostCommitGh2KnowledgePrebuild();
var
  PythonExe, Args: String;
  ResultCode: Integer;
begin
  if not (TxNeedPost and (TxNeedKnowledge or TxNeedR9)) then
    Exit;

#ifdef ROOK_TEST_HARNESS
  if GetEnv('ROOK_TEST_SKIP_PYTHON') = '1' then
  begin
    Log('ROOK_TEST_HARNESS: skipping post-commit GH2 knowledge prebuild.');
    Exit;
  end;
#endif

  PythonExe := GetBundledPythonExe();
  if not FileExists(PythonExe) then
  begin
    Log('WARNING: Skipping post-commit GH2 knowledge prebuild; bundled private Python is missing: ' + PythonExe);
    Exit;
  end;

  Args :=
    '"' + TxAppDir + '\post_install.py"' +
    ' --install-dir "' + TxAppDir + '"' +
    ' --runtime-root "' + TxLocalRookRoot + '"' +
    ' --prebuild-gh2-index';
  Log('Post-commit GH2 knowledge prebuild: ' + PythonExe + ' ' + Args);
  if not Exec(PythonExe, Args, '', SW_HIDE, ewWaitUntilTerminated, ResultCode) then
  begin
    Log('WARNING: Post-commit GH2 knowledge prebuild failed to launch.');
    Exit;
  end;
  if ResultCode <> 0 then
    Log('WARNING: Post-commit GH2 knowledge prebuild exited with code ' + IntToStr(ResultCode));
end;

// ---------------------------------------------------------------------------
// Process Checks (scoped to selected components)
// ---------------------------------------------------------------------------

function IsProcessRunning(const ImageName: String): Boolean;
var
  ResultCode: Integer;
  CmdLine: String;
#ifdef ROOK_TEST_HARNESS
  FakeProcs: String;
#endif
begin
#ifdef ROOK_TEST_HARNESS
  FakeProcs := GetRookTestFakeProcesses();
  if FakeProcs <> '' then
  begin
    if Pos(Lowercase(ImageName), FakeProcs) > 0 then
    begin
      Result := True;
      Exit;
    end;
  end;
  if GetEnv('ROOK_TEST_IGNORE_REAL_PROCS') = '1' then
  begin
    Result := False;
    Exit;
  end;
#endif
  CmdLine := '/C tasklist /FI "IMAGENAME eq ' + ImageName + '" /NH | find /I "' + ImageName + '" >NUL';
  Result := Exec('cmd.exe', CmdLine, '', SW_HIDE, ewWaitUntilTerminated, ResultCode) and (ResultCode = 0);
end;

function IsRhinoHostRunning(): Boolean;
begin
  Result :=
    IsProcessRunning('Rhino.exe') or
    IsProcessRunning('Rhinoceros.exe') or
    IsProcessRunning('Revit.exe');
end;

// ---------------------------------------------------------------------------
// Registry Snapshot, Write, Verification & Restore
// ---------------------------------------------------------------------------

procedure CaptureRegSubkeyRecursive(RootKey: Integer; const BaseKey, RelSubkey: String; var Snap: TPluginRegSnapshot);
var
  FullKey, ChildRel: String;
  ValNames, SubNames: TArrayOfString;
  I, SkIdx, VIdx: Integer;
  Rec: TRegSnapshotValue;
  SVal: String;
  DVal: Cardinal;
  BVal: AnsiString;
begin
  if RelSubkey = '' then
    FullKey := BaseKey
  else
  begin
    FullKey := BaseKey + '\' + RelSubkey;
    SkIdx := GetArrayLength(Snap.Subkeys);
    SetArrayLength(Snap.Subkeys, SkIdx + 1);
    Snap.Subkeys[SkIdx] := RelSubkey;
  end;

  if RegGetValueNames(RootKey, FullKey, ValNames) then
  begin
    for I := 0 to GetArrayLength(ValNames) - 1 do
    begin
      Rec.RelSubkey := RelSubkey;
      Rec.Name := ValNames[I];
      Rec.StrVal := '';
      Rec.DWordVal := 0;
      Rec.BinVal := '';
      if RegQueryStringValue(RootKey, FullKey, ValNames[I], SVal) then
      begin
        Rec.Kind := 1;
        Rec.StrVal := SVal;
        VIdx := GetArrayLength(Snap.Values);
        SetArrayLength(Snap.Values, VIdx + 1);
        Snap.Values[VIdx] := Rec;
      end
      else if RegQueryDWordValue(RootKey, FullKey, ValNames[I], DVal) then
      begin
        Rec.Kind := 2;
        Rec.DWordVal := DVal;
        VIdx := GetArrayLength(Snap.Values);
        SetArrayLength(Snap.Values, VIdx + 1);
        Snap.Values[VIdx] := Rec;
      end
      else if RegQueryMultiStringValue(RootKey, FullKey, ValNames[I], SVal) then
      begin
        Rec.Kind := 3;
        Rec.StrVal := SVal;
        VIdx := GetArrayLength(Snap.Values);
        SetArrayLength(Snap.Values, VIdx + 1);
        Snap.Values[VIdx] := Rec;
      end
      else if RegQueryBinaryValue(RootKey, FullKey, ValNames[I], BVal) then
      begin
        Rec.Kind := 4;
        Rec.BinVal := BVal;
        VIdx := GetArrayLength(Snap.Values);
        SetArrayLength(Snap.Values, VIdx + 1);
        Snap.Values[VIdx] := Rec;
      end;
    end;
  end;

  if RegGetSubkeyNames(RootKey, FullKey, SubNames) then
  begin
    for I := 0 to GetArrayLength(SubNames) - 1 do
    begin
      if RelSubkey = '' then
        ChildRel := SubNames[I]
      else
        ChildRel := RelSubkey + '\' + SubNames[I];
      CaptureRegSubkeyRecursive(RootKey, BaseKey, ChildRel, Snap);
    end;
  end;
end;

procedure CaptureRegKeySnapshot(RootKey: Integer; const Subkey: String; var Snap: TPluginRegSnapshot);
begin
  Snap.Exists := False;
  Snap.BaseKey := Subkey;
  SetArrayLength(Snap.Subkeys, 0);
  SetArrayLength(Snap.Values, 0);

  if not RegKeyExists(RootKey, Subkey) then
    Exit;
  Snap.Exists := True;
  CaptureRegSubkeyRecursive(RootKey, Subkey, '', Snap);
end;

procedure EnsureRegKeyExists(RootKey: Integer; const KeyPath: String);
var
  TmpName: String;
begin
  if KeyPath = '' then
    Exit;
  if RegKeyExists(RootKey, KeyPath) then
    Exit;
  TmpName := '__rook_tmp_create__';
  if RegWriteStringValue(RootKey, KeyPath, TmpName, '') then
    RegDeleteValue(RootKey, KeyPath, TmpName);
end;

procedure RestoreRegKeySnapshot(RootKey: Integer; const Snap: TPluginRegSnapshot);
var
  I: Integer;
  TargetKey: String;
begin
  if Snap.BaseKey = '' then
    Exit;
  RegDeleteKeyIncludingSubkeys(RootKey, Snap.BaseKey);
  if not Snap.Exists then
    Exit;
  EnsureRegKeyExists(RootKey, Snap.BaseKey);
  for I := 0 to GetArrayLength(Snap.Subkeys) - 1 do
  begin
    if Snap.Subkeys[I] <> '' then
      EnsureRegKeyExists(RootKey, Snap.BaseKey + '\' + Snap.Subkeys[I]);
  end;
  for I := 0 to GetArrayLength(Snap.Values) - 1 do
  begin
    if Snap.Values[I].RelSubkey = '' then
      TargetKey := Snap.BaseKey
    else
      TargetKey := Snap.BaseKey + '\' + Snap.Values[I].RelSubkey;
    case Snap.Values[I].Kind of
      1: RegWriteStringValue(RootKey, TargetKey, Snap.Values[I].Name, Snap.Values[I].StrVal);
      2: RegWriteDWordValue(RootKey, TargetKey, Snap.Values[I].Name, Snap.Values[I].DWordVal);
      3: RegWriteMultiStringValue(RootKey, TargetKey, Snap.Values[I].Name, Snap.Values[I].StrVal);
      4: RegWriteBinaryValue(RootKey, TargetKey, Snap.Values[I].Name, Snap.Values[I].BinVal);
    end;
  end;
end;

function WriteHostPluginRegistry(const HostRegVersion, NativePath, CompanionPath: String): Boolean;
var
  NativeBase, CompBase: String;
begin
  Result := False;
  NativeBase := GetRookHkcuRhinoRoot() + '\' + HostRegVersion + '\Plug-Ins\' + ROOK_NATIVE_GUID;
  CompBase := GetRookHkcuRhinoRoot() + '\' + HostRegVersion + '\Plug-Ins\' + ROOK_COMPANION_GUID;

  if not RegWriteStringValue(HKCU, NativeBase, 'Name', 'RookNative') then Exit;
  if not RegWriteStringValue(HKCU, NativeBase, 'EnglishName', 'RookNative') then Exit;
  if not RegWriteStringValue(HKCU, NativeBase, 'Organization', 'Bringfire') then Exit;
  if not RegWriteStringValue(HKCU, NativeBase, 'Address', '') then Exit;
  if not RegWriteStringValue(HKCU, NativeBase, 'Country', '') then Exit;
  if not RegWriteStringValue(HKCU, NativeBase, 'Phone', '') then Exit;
  if not RegWriteStringValue(HKCU, NativeBase, 'EMail', '') then Exit;
  if not RegWriteStringValue(HKCU, NativeBase, 'WebSite', 'https://github.com/bringfire/rook-release') then Exit;
  if not RegWriteStringValue(HKCU, NativeBase, 'UpdateURL', 'https://github.com/bringfire/rook-release/releases') then Exit;
  if not RegWriteStringValue(HKCU, NativeBase, 'Fax', '') then Exit;
  if not RegWriteStringValue(HKCU, NativeBase, 'Description', 'RookNative - High-performance Rhino bridge for Claude Code') then Exit;
  if not RegWriteStringValue(HKCU, NativeBase, 'RegPath', '\\HKEY_CURRENT_USER\' + NativeBase) then Exit;
  if not RegWriteStringValue(HKCU, NativeBase + '\PlugIn', 'FileName', NativePath) then Exit;
  if not RegWriteDWordValue(HKCU, NativeBase, 'Type', 16) then Exit;
  if not RegWriteDWordValue(HKCU, NativeBase, 'IsDotNETPlugIn', 0) then Exit;
  if not RegWriteDWordValue(HKCU, NativeBase, 'LoadMode', 1) then Exit;
  if not RegWriteDWordValue(HKCU, NativeBase, 'LoadProtection', 1) then Exit;
  if not RegWriteDWordValue(HKCU, NativeBase, 'AddToHelpMenu', 0) then Exit;
  if not RegWriteDWordValue(HKCU, NativeBase, 'DirectoryInstall', 0) then Exit;
  if not RegWriteStringValue(HKCU, NativeBase + '\CommandList', 'AIGumball', '2;AIGumball') then Exit;

  if (HostRegVersion = '8.0') or (HostRegVersion = '9.0') then
    RegDeleteValue(HKCU, CompBase, 'RuiFile');

  if not RegWriteStringValue(HKCU, CompBase, 'Name', 'Rook') then Exit;
  if not RegWriteStringValue(HKCU, CompBase, 'EnglishName', 'Rook') then Exit;
  if not RegWriteStringValue(HKCU, CompBase, 'Organization', 'Bringfire') then Exit;
  if not RegWriteStringValue(HKCU, CompBase, 'Address', '') then Exit;
  if not RegWriteStringValue(HKCU, CompBase, 'Country', '') then Exit;
  if not RegWriteStringValue(HKCU, CompBase, 'Phone', '') then Exit;
  if not RegWriteStringValue(HKCU, CompBase, 'EMail', '') then Exit;
  if not RegWriteStringValue(HKCU, CompBase, 'WebSite', 'https://github.com/bringfire/rook-release') then Exit;
  if not RegWriteStringValue(HKCU, CompBase, 'UpdateURL', 'https://github.com/bringfire/rook-release/releases') then Exit;
  if not RegWriteStringValue(HKCU, CompBase, 'Fax', '') then Exit;
  if not RegWriteStringValue(HKCU, CompBase, 'Description', 'Rook for Rhino 3D - HTTP server enabling AI-powered CAD operations') then Exit;
  if not RegWriteStringValue(HKCU, CompBase, 'RegPath', '\\HKEY_CURRENT_USER\' + CompBase) then Exit;
  if not RegWriteStringValue(HKCU, CompBase + '\PlugIn', 'FileName', CompanionPath) then Exit;
  if not RegWriteDWordValue(HKCU, CompBase, 'Type', 16) then Exit;
  if not RegWriteDWordValue(HKCU, CompBase, 'IsDotNETPlugIn', 1) then Exit;
  if not RegWriteDWordValue(HKCU, CompBase, 'LoadMode', 2) then Exit;
  if not RegWriteDWordValue(HKCU, CompBase, 'LoadProtection', 1) then Exit;
  if not RegWriteDWordValue(HKCU, CompBase, 'AddToHelpMenu', 0) then Exit;
  if not RegWriteDWordValue(HKCU, CompBase, 'DirectoryInstall', 0) then Exit;
  if not RegWriteStringValue(HKCU, CompBase + '\CommandList', 'RestartRookChatService', '2;RestartRookChatService') then Exit;
  if not RegWriteStringValue(HKCU, CompBase + '\CommandList', 'ShowRookChat', '2;ShowRookChat') then Exit;
  if not RegWriteStringValue(HKCU, CompBase + '\CommandList', 'ShowRookKnowledgeGraph', '2;ShowRookKnowledgeGraph') then Exit;
  if not RegWriteStringValue(HKCU, CompBase + '\CommandList', 'ShowRookVision', '2;ShowRookVision') then Exit;
  if not RegWriteStringValue(HKCU, CompBase + '\CommandList', 'UVBoxMapping', '2;UVBoxMapping') then Exit;

  Result := True;
end;

function VerifyRegistryStringValue(const BaseKey, ValueName, ExpectedValue: String): Boolean;
var
  ActualValue: String;
begin
  Result := False;
  if not RegQueryStringValue(HKCU, BaseKey, ValueName, ActualValue) then
  begin
    Log('Rhino plugin verification failed: missing ' + BaseKey + '\' + ValueName);
    Exit;
  end;
  if CompareText(ActualValue, ExpectedValue) <> 0 then
  begin
    Log('Rhino plugin verification failed: ' + BaseKey + '\' + ValueName + ' expected "' + ExpectedValue + '", got "' + ActualValue + '"');
    Exit;
  end;
  Result := True;
end;

function VerifyRegistryDWordValue(const BaseKey, ValueName: String; ExpectedValue: Cardinal): Boolean;
var
  ActualValue: Cardinal;
begin
  Result := False;
  if not RegQueryDWordValue(HKCU, BaseKey, ValueName, ActualValue) then
  begin
    Log('Rhino plugin verification failed: missing ' + BaseKey + '\' + ValueName);
    Exit;
  end;
  if ActualValue <> ExpectedValue then
  begin
    Log('Rhino plugin verification failed: ' + BaseKey + '\' + ValueName + ' had unexpected value');
    Exit;
  end;
  Result := True;
end;

function VerifyCommandListValue(const HostRegVersion, Guid, CommandName: String): Boolean;
begin
  Result := VerifyRegistryStringValue(
    GetRookHkcuRhinoRoot() + '\' + HostRegVersion + '\Plug-Ins\' + Guid + '\CommandList',
    CommandName,
    '2;' + CommandName);
end;

function VerifyPluginRegistration(const HostRegVersion, Guid, FileName: String; IsDotNet: Cardinal; LoadMode: Cardinal): Boolean;
var
  BaseKey: String;
  PluginName: String;
  Description: String;
  RegPath: String;
  RequiredStringValues: TArrayOfString;
  RequiredCommandValues: TArrayOfString;
  I: Integer;
begin
  Result := False;
  BaseKey := GetRookHkcuRhinoRoot() + '\' + HostRegVersion + '\Plug-Ins\' + Guid;

  if not FileExists(FileName) then
  begin
    Log('Rhino plugin verification failed: file missing: ' + FileName);
    Exit;
  end;

  if CompareText(Guid, ROOK_NATIVE_GUID) = 0 then
  begin
    PluginName := 'RookNative';
    Description := 'RookNative - High-performance Rhino bridge for Claude Code';
    SetArrayLength(RequiredCommandValues, 1);
    RequiredCommandValues[0] := 'AIGumball';
  end
  else
  begin
    PluginName := 'Rook';
    Description := 'Rook for Rhino 3D - HTTP server enabling AI-powered CAD operations';
    SetArrayLength(RequiredCommandValues, 5);
    RequiredCommandValues[0] := 'RestartRookChatService';
    RequiredCommandValues[1] := 'ShowRookChat';
    RequiredCommandValues[2] := 'ShowRookKnowledgeGraph';
    RequiredCommandValues[3] := 'ShowRookVision';
    RequiredCommandValues[4] := 'UVBoxMapping';
  end;

  RegPath := '\\HKEY_CURRENT_USER\' + BaseKey;

  SetArrayLength(RequiredStringValues, 16);
  RequiredStringValues[0] := 'Name';
  RequiredStringValues[1] := PluginName;
  RequiredStringValues[2] := 'EnglishName';
  RequiredStringValues[3] := PluginName;
  RequiredStringValues[4] := 'Organization';
  RequiredStringValues[5] := 'Bringfire';
  RequiredStringValues[6] := 'Description';
  RequiredStringValues[7] := Description;
  RequiredStringValues[8] := 'RegPath';
  RequiredStringValues[9] := RegPath;
  RequiredStringValues[10] := 'WebSite';
  RequiredStringValues[11] := 'https://github.com/bringfire/rook-release';
  RequiredStringValues[12] := 'UpdateURL';
  RequiredStringValues[13] := 'https://github.com/bringfire/rook-release/releases';
  RequiredStringValues[14] := 'PlugIn\FileName';
  RequiredStringValues[15] := FileName;

  for I := 0 to (GetArrayLength(RequiredStringValues) div 2) - 1 do
  begin
    if RequiredStringValues[I * 2] = 'PlugIn\FileName' then
    begin
      if not VerifyRegistryStringValue(BaseKey + '\PlugIn', 'FileName', RequiredStringValues[(I * 2) + 1]) then
        Exit;
    end
    else if not VerifyRegistryStringValue(BaseKey, RequiredStringValues[I * 2], RequiredStringValues[(I * 2) + 1]) then
      Exit;
  end;

  if ((HostRegVersion = '8.0') or (HostRegVersion = '9.0')) and (IsDotNet = 1) and RegValueExists(HKCU, BaseKey, 'RuiFile') then
  begin
    Log('Rhino plugin verification failed: obsolete RuiFile value remains at ' + BaseKey);
    Exit;
  end;

  if not VerifyRegistryDWordValue(BaseKey, 'Type', 16) then Exit;
  if not VerifyRegistryDWordValue(BaseKey, 'IsDotNETPlugIn', IsDotNet) then Exit;
  if not VerifyRegistryDWordValue(BaseKey, 'LoadMode', LoadMode) then Exit;
  if not VerifyRegistryDWordValue(BaseKey, 'LoadProtection', 1) then Exit;
  if not VerifyRegistryDWordValue(BaseKey, 'AddToHelpMenu', 0) then Exit;
  if not VerifyRegistryDWordValue(BaseKey, 'DirectoryInstall', 0) then Exit;

  for I := 0 to GetArrayLength(RequiredCommandValues) - 1 do
  begin
    if not VerifyCommandListValue(HostRegVersion, Guid, RequiredCommandValues[I]) then
      Exit;
  end;

  Result := True;
end;

// ---------------------------------------------------------------------------
// Candidate & Steady-State Payload Completeness + Purity Checks
// ---------------------------------------------------------------------------

function CheckFilesPresent(const BaseDir: String; const RelPaths: TArrayOfString; var MissingPath: String): Boolean;
var
  I: Integer;
  Full: String;
begin
  Result := True;
  MissingPath := '';
  for I := 0 to GetArrayLength(RelPaths) - 1 do
  begin
    Full := BaseDir + '\' + RelPaths[I];
    if not FileExists(Full) then
    begin
      MissingPath := Full;
      Result := False;
      Exit;
    end;
  end;
end;

function CheckCommonNativeAndNotices(const TargetDir: String; var MissingPath: String): Boolean;
var
  Files: TArrayOfString;
begin
  SetArrayLength(Files, 36);
  Files[0] := 'RookNative.rhp';
  Files[1] := 'concrt140.dll';
  Files[2] := 'msvcp140.dll';
  Files[3] := 'vcruntime140.dll';
  Files[4] := 'vcruntime140_1.dll';
  Files[5] := 'mfc140.dll';
  Files[6] := 'mfc140u.dll';
  Files[7] := 'TKernel.dll';
  Files[8] := 'TKMath.dll';
  Files[9] := 'TKG2d.dll';
  Files[10] := 'TKG3d.dll';
  Files[11] := 'TKGeomBase.dll';
  Files[12] := 'TKGeomAlgo.dll';
  Files[13] := 'TKBRep.dll';
  Files[14] := 'TKTopAlgo.dll';
  Files[15] := 'TKPrim.dll';
  Files[16] := 'TKBO.dll';
  Files[17] := 'TKShHealing.dll';
  Files[18] := 'ffmpeg\ffmpeg.exe';
  Files[19] := 'ffmpeg\ffmpeg-provenance.json';
  Files[20] := 'ffmpeg\LICENSE.FFmpeg.txt';
  Files[21] := 'ffmpeg\LICENSE.zlib.txt';
  Files[22] := 'ffmpeg\NOTICE.FFmpeg.txt';
  Files[23] := 'ffmpeg\SOURCE.FFmpeg.txt';
  Files[24] := 'ffmpeg\README.md';
  Files[25] := 'notices\occt\LICENSE_LGPL_21.txt';
  Files[26] := 'notices\occt\OCCT_LGPL_EXCEPTION.txt';
  Files[27] := 'notices\occt\NOTICE.OCCT.txt';
  Files[28] := 'notices\occt\SOURCE.OCCT.txt';
  Files[29] := 'notices\cpp-httplib\LICENSE';
  Files[30] := 'notices\nlohmann-json\LICENSE.MIT';
  Files[31] := 'notices\fonts\OFL-Archivo.txt';
  Files[32] := 'notices\fonts\OFL-CormorantGaramond.txt';
  Files[33] := 'notices\fonts\OFL-EBGaramond.txt';
  Files[34] := 'notices\fonts\OFL-JetBrainsMono.txt';
  Files[35] := 'notices\fonts\SOURCES.md';
  Result := CheckFilesPresent(TargetDir, Files, MissingPath);
end;

function IsForbiddenAutocadDllName(const LowName: String): Boolean;
begin
  Result :=
    (LowName = 'accoremgd.dll') or (LowName = 'acdbmgd.dll') or (LowName = 'acdbmgdbrep.dll') or
    (LowName = 'acmgd.dll') or (LowName = 'accui.dll') or (LowName = 'acdx.dll') or
    (LowName = 'acmr.dll') or (LowName = 'acseamless.dll') or (LowName = 'actcmgd.dll') or
    (LowName = 'acwindows.dll') or (LowName = 'aduimgd.dll') or (LowName = 'aduipalettes.dll') or
    (LowName = 'adwindows.dll');
end;

function IsForbiddenRevitDllName(const LowName: String): Boolean;
begin
  Result :=
    (LowName = 'revitapi.dll') or (LowName = 'revitapiui.dll') or (LowName = 'revitapiifc.dll') or
    (LowName = 'revitapisteel.dll') or (LowName = 'revitapimacros.dll') or (LowName = 'revitaddinutility.dll') or
    (LowName = 'rhinoinside.revit.dll') or (LowName = 'rhinoinside.revit.addin.dll') or
    (LowName = 'rhinoinside.revit.external.dll') or (LowName = 'rhinoinside.revit.native.dll') or
    (LowName = 'uiframework.dll') or (LowName = 'adwindows.dll');
end;

function CheckRhino9TreePurity(const DirPath, PkgRoot: String; var Violation: String): Boolean;
var
  FindRec: TFindRec;
  ItemPath, LowName, ExpectedCad, ExpectedBim: String;
begin
  Result := True;
  Violation := '';
  ExpectedCad := Lowercase(RemoveBackslashUnlessRoot(ExpandFileName(PkgRoot + '\net8.0\RookCad.dll')));
  ExpectedBim := Lowercase(RemoveBackslashUnlessRoot(ExpandFileName(PkgRoot + '\net8.0\RookBim.dll')));
  if FindFirst(DirPath + '\*', FindRec) then
  begin
    try
      repeat
        if (FindRec.Name <> '.') and (FindRec.Name <> '..') then
        begin
          ItemPath := DirPath + '\' + FindRec.Name;
          LowName := Lowercase(FindRec.Name);
          if (FindRec.Attributes and FILE_ATTRIBUTE_DIRECTORY) <> 0 then
          begin
            if (LowName = 'net7.0') or (LowName = 'net48') then
            begin
              Violation := 'Forbidden runtime dir in Rhino 9 package: ' + ItemPath;
              Result := False;
              Break;
            end;
            if not CheckRhino9TreePurity(ItemPath, PkgRoot, Violation) then
            begin
              Result := False;
              Break;
            end;
          end
          else
          begin
            if IsForbiddenAutocadDllName(LowName) or IsForbiddenRevitDllName(LowName) then
            begin
              Violation := 'Forbidden host DLL in Rhino 9 package: ' + ItemPath;
              Result := False;
              Break;
            end;
            if (LowName = 'rookcad.dll') and (Lowercase(ExpandFileName(ItemPath)) <> ExpectedCad) then
            begin
              Violation := 'Misplaced RookCad.dll in Rhino 9 package: ' + ItemPath;
              Result := False;
              Break;
            end;
            if (LowName = 'rookbim.dll') and (Lowercase(ExpandFileName(ItemPath)) <> ExpectedBim) then
            begin
              Violation := 'Misplaced RookBim.dll in Rhino 9 package: ' + ItemPath;
              Result := False;
              Break;
            end;
          end;
        end;
      until not FindNext(FindRec);
    finally
      FindClose(FindRec);
    end;
  end;
end;

function VerifyRhino8DirCompleteness(const R8Dir: String; RequireChatManifest: Boolean; var Reason: String): Boolean;
var
  Files: TArrayOfString;
  Missing: String;
begin
  Result := False;
  Reason := '';
  if not CheckCommonNativeAndNotices(R8Dir, Missing) then
  begin
    Reason := 'Rhino 8 payload missing required file: ' + Missing;
    Exit;
  end;
  SetArrayLength(Files, 17);
  Files[0] := 'net8.0\Rook.rhp';
  Files[1] := 'net8.0\Rook.deps.json';
  Files[2] := 'net8.0\Rook.runtimeconfig.json';
  Files[3] := 'net8.0\RookCad.dll';
  Files[4] := 'net8.0\Microsoft.Web.WebView2.Core.dll';
  Files[5] := 'net8.0\Microsoft.Web.WebView2.WinForms.dll';
  Files[6] := 'net8.0\Microsoft.Web.WebView2.Wpf.dll';
  Files[7] := 'net8.0\System.Drawing.Common.dll';
  Files[8] := 'net8.0\System.Security.Cryptography.ProtectedData.dll';
  Files[9] := 'net8.0\runtimes\win-x64\native\WebView2Loader.dll';
  Files[10] := 'net8.0\vision-models\fal\catalog.json';
  Files[11] := 'net7.0\Rook.rhp';
  Files[12] := 'net7.0\Rook.deps.json';
  Files[13] := 'net7.0\Rook.runtimeconfig.json';
  Files[14] := 'net48\Rook.rhp';
  Files[15] := 'net48\RookBim.dll';
  Files[16] := 'net8.0\RookBim.dll';
  if not CheckFilesPresent(R8Dir, Files, Missing) then
  begin
    Reason := 'Rhino 8 companion payload missing required file: ' + Missing;
    Exit;
  end;
  if RequireChatManifest then
  begin
    SetArrayLength(Files, 4);
    Files[0] := 'RookChatService.json';
    Files[1] := 'net8.0\RookChatService.json';
    Files[2] := 'net7.0\RookChatService.json';
    Files[3] := 'net48\RookChatService.json';
    if not CheckFilesPresent(R8Dir, Files, Missing) then
    begin
      Reason := 'Rhino 8 chat manifest missing: ' + Missing;
      Exit;
    end;
  end;
  Result := True;
end;

function VerifyRhino9DirCompleteness(const R9Dir: String; RequireChatManifest: Boolean; var Reason: String): Boolean;
var
  Files: TArrayOfString;
  Missing, Violation: String;
begin
  Result := False;
  Reason := '';
  if not FileExists(R9Dir + '\manifest.yml') then
  begin
    Reason := 'Rhino 9 payload missing manifest.yml: ' + R9Dir + '\manifest.yml';
    Exit;
  end;
  if not CheckCommonNativeAndNotices(R9Dir, Missing) then
  begin
    Reason := 'Rhino 9 payload missing required file: ' + Missing;
    Exit;
  end;
  SetArrayLength(Files, 20);
  Files[0] := 'net8.0\Rook.rhp';
  Files[1] := 'net8.0\Rook.deps.json';
  Files[2] := 'net8.0\Rook.runtimeconfig.json';
  Files[3] := 'net8.0\RookCad.dll';
  Files[4] := 'net8.0\Microsoft.Web.WebView2.Core.dll';
  Files[5] := 'net8.0\Microsoft.Web.WebView2.WinForms.dll';
  Files[6] := 'net8.0\Microsoft.Web.WebView2.Wpf.dll';
  Files[7] := 'net8.0\System.Drawing.Common.dll';
  Files[8] := 'net8.0\System.Security.Cryptography.ProtectedData.dll';
  Files[9] := 'net8.0\runtimes\win-x64\native\WebView2Loader.dll';
  Files[10] := 'net8.0\vision-models\fal\catalog.json';
  Files[11] := 'net8.0\Rook.Gh2.dll';
  Files[12] := 'net8.0\Rook.Gh2.deps.json';
  Files[13] := 'net8.0\Rook.Gh2.Reader.dll';
  Files[14] := 'net8.0\Rook.Gh2.Support.dll';
  Files[15] := 'net8.0\Rook.Gh2.GraphRoots.dll';
  Files[16] := 'net8.0\gh2-contracts\examined-types-table.json';
  Files[17] := 'net8.0\gh2-contracts\limits.json';
  Files[18] := 'net8.0\gh2-contracts\refusal-codes.json';
  Files[19] := 'net8.0\RookBim.dll';
  if not CheckFilesPresent(R9Dir, Files, Missing) then
  begin
    Reason := 'Rhino 9 companion/GH2 payload missing required file: ' + Missing;
    Exit;
  end;
  if RequireChatManifest then
  begin
    SetArrayLength(Files, 2);
    Files[0] := 'RookChatService.json';
    Files[1] := 'net8.0\RookChatService.json';
    if not CheckFilesPresent(R9Dir, Files, Missing) then
    begin
      Reason := 'Rhino 9 chat manifest missing: ' + Missing;
      Exit;
    end;
  end;
  if not CheckRhino9TreePurity(R9Dir, R9Dir, Violation) then
  begin
    Reason := Violation;
    Exit;
  end;
  Result := True;
end;

function VerifyGhMediaDirCompleteness(const GhMDir: String; var Reason: String): Boolean;
var
  Files: TArrayOfString;
  Missing: String;
begin
  Result := False;
  Reason := '';
  SetArrayLength(Files, 2);
  Files[0] := 'Rook.GhMedia.gha';
  Files[1] := 'Rook.GhMedia.deps.json';
  if not CheckFilesPresent(GhMDir, Files, Missing) then
  begin
    Reason := 'GhMedia payload missing required file: ' + Missing;
    Exit;
  end;
  Result := True;
end;

function VerifyRhinoPluginInstall(): Boolean;
var
  Reason, R8Dir, R9Dir, GhMDir, ManifestTxt: String;
begin
  Result := True;
  Reason := '';

#ifdef ROOK_TEST_HARNESS
  if GetRookTestFault() = 'fail-verify' then
  begin
    Log('ROOK_TEST_HARNESS: forced VerifyRhinoPluginInstall failure.');
    Result := False;
    Exit;
  end;
#endif

  if TxNeedR8 then
  begin
    R8Dir := GetR8LiveDir();
    if not VerifyRhino8DirCompleteness(R8Dir, TxNeedPost, Reason) then
    begin
      Log('Rhino 8 install verification failed: ' + Reason);
      Result := False;
      Exit;
    end;
    if not (
      VerifyPluginRegistration('8.0', ROOK_NATIVE_GUID, R8Dir + '\RookNative.rhp', 0, 1) and
      VerifyPluginRegistration('8.0', ROOK_COMPANION_GUID, R8Dir + '\net8.0\Rook.rhp', 1, 2)) then
    begin
      Log('Rhino 8 HKCU registration verification failed.');
      Result := False;
      Exit;
    end;
  end;

  if TxNeedR9 then
  begin
    R9Dir := GetR9LiveDir();
    if not VerifyRhino9DirCompleteness(R9Dir, TxNeedPost, Reason) then
    begin
      Log('Rhino 9 install verification failed: ' + Reason);
      Result := False;
      Exit;
    end;
    if not ReadTextUtf8File(GetR9PkgBase() + '\manifest.txt', ManifestTxt) then
    begin
      Log('Rhino 9 install verification failed: missing manifest.txt');
      Result := False;
      Exit;
    end;
    if Trim(ManifestTxt) <> GetAppVersionStr() then
    begin
      Log('Rhino 9 install verification failed: manifest.txt mismatch');
      Result := False;
      Exit;
    end;
    if not (
      VerifyPluginRegistration('9.0', ROOK_NATIVE_GUID, R9Dir + '\RookNative.rhp', 0, 1) and
      VerifyPluginRegistration('9.0', ROOK_COMPANION_GUID, R9Dir + '\net8.0\Rook.rhp', 1, 2)) then
    begin
      Log('Rhino 9 HKCU registration verification failed.');
      Result := False;
      Exit;
    end;
  end;

  if TxNeedGhM then
  begin
    GhMDir := GetGhMLiveDir();
    if not VerifyGhMediaDirCompleteness(GhMDir, Reason) then
    begin
      Log('GhMedia install verification failed: ' + Reason);
      Result := False;
      Exit;
    end;
  end;

  if TxNeedKnowledge then
  begin
    if not FileExists(TxAppDir + '\knowledge\gh2\manifest.json') then
    begin
      Log('Knowledge install verification failed: missing knowledge\gh2\manifest.json');
      Result := False;
      Exit;
    end;
  end;

  Log('Steady-state plugin verification succeeded.');
end;

// ---------------------------------------------------------------------------
// Transaction Snapshots, Atomic Swap, Rollback & Legacy 1.8.0 Retirement
// ---------------------------------------------------------------------------

function TryAddAppEntryBackup(const RelPath: String; IsDir: Boolean): Boolean;
var
  Src, Dst: String;
  Idx: Integer;
  Entry: TAppEntryBackup;
begin
  Result := True;
  Src := TxAppDir + '\' + RelPath;
  Dst := TxAppBackupDir + '\' + RelPath;
  Entry.RelPath := RelPath;
  Entry.IsDir := IsDir;
  Entry.HadPrior := False;

  if IsDir then
  begin
    if DirExists(Src) then
    begin
      if not MoveSameVolumeWithRetry(Src, Dst) then
      begin
        Log('ERROR: failed to move app directory ' + Src + ' -> ' + Dst);
        Result := False;
        Exit;
      end;
      Entry.HadPrior := True;
    end;
  end
  else
  begin
    if FileExists(Src) then
    begin
      if not MoveSameVolumeWithRetry(Src, Dst) then
      begin
        Log('ERROR: failed to move app file ' + Src + ' -> ' + Dst);
        Result := False;
        Exit;
      end;
      Entry.HadPrior := True;
    end;
  end;

  Idx := GetArrayLength(AppEntryBackups);
  SetArrayLength(AppEntryBackups, Idx + 1);
  AppEntryBackups[Idx] := Entry;
end;

function TryAddLocalEntryBackup(const RelPath: String; IsDir: Boolean): Boolean;
var
  Src, Dst: String;
  Idx: Integer;
  Entry: TAppEntryBackup;
begin
  Result := True;
  Src := TxLocalRookRoot + '\' + RelPath;
  Dst := TxLocalBackupDir + '\' + RelPath;
  Entry.RelPath := RelPath;
  Entry.IsDir := IsDir;
  Entry.HadPrior := False;

  if IsDir then
  begin
    if DirExists(Src) then
    begin
      if not MoveSameVolumeWithRetry(Src, Dst) then
      begin
        Log('ERROR: failed to move local directory ' + Src + ' -> ' + Dst);
        Result := False;
        Exit;
      end;
      Entry.HadPrior := True;
    end;
  end
  else
  begin
    if FileExists(Src) then
    begin
      if not MoveSameVolumeWithRetry(Src, Dst) then
      begin
        Log('ERROR: failed to move local file ' + Src + ' -> ' + Dst);
        Result := False;
        Exit;
      end;
      Entry.HadPrior := True;
    end;
  end;

  Idx := GetArrayLength(LocalEntryBackups);
  SetArrayLength(LocalEntryBackups, Idx + 1);
  LocalEntryBackups[Idx] := Entry;
end;

function TrySnapshotClientFile(const LivePath, BackupName: String): Boolean;
var
  Idx: Integer;
  Rec: TClientFileBackup;
begin
  Result := True;
  Rec.LivePath := LivePath;
  Rec.BackupPath := ExtractFileDir(LivePath) + '\.rook-tx-backup-' + TxGuid + '-' + BackupName;
  Rec.HadPrior := FileExists(LivePath);
  if Rec.HadPrior then
  begin
#ifdef ROOK_TEST_HARNESS
    if (GetRookTestFault() = 'fail-snapshot') and (GetArrayLength(ClientFileBackups) >= 1) then
    begin
      Log('ROOK_TEST_HARNESS: forced TrySnapshotClientFile failure on ' + LivePath);
      Result := False;
      Exit;
    end;
#endif
    if not CopyFile(LivePath, Rec.BackupPath, False) then
    begin
      Log('ERROR: failed to snapshot client config ' + LivePath + ' -> ' + Rec.BackupPath);
      Result := False;
      Exit;
    end;
  end;
  Idx := GetArrayLength(ClientFileBackups);
  SetArrayLength(ClientFileBackups, Idx + 1);
  ClientFileBackups[Idx] := Rec;
end;

// Backs up the live counterpart of every file under SourceDir, and nothing else in LiveDir.
// post_install.py never writes behind a link, so linked paths are left out.
function TrySnapshotCounterparts(const SourceDir, LiveDir: String): Boolean;
var
  FindRec: TFindRec;
  LivePath: String;
begin
  Result := True;
  if IsReparsePointPath(LiveDir) then
    Exit;
  if FindFirst(SourceDir + '\*', FindRec) then
  begin
    try
      repeat
        LivePath := LiveDir + '\' + FindRec.Name;
        if (FindRec.Name <> '.') and (FindRec.Name <> '..') and (not IsReparsePointPath(LivePath)) then
        begin
          if (FindRec.Attributes and FILE_ATTRIBUTE_DIRECTORY) <> 0 then
            Result := TrySnapshotCounterparts(SourceDir + '\' + FindRec.Name, LivePath)
          else
            Result := TrySnapshotClientFile(LivePath, FindRec.Name);
        end;
      until (not Result) or (not FindNext(FindRec));
    finally
      FindClose(FindRec);
    end;
  end;
end;

procedure CleanupPreflightScratch();
var
  I: Integer;
begin
  for I := 0 to GetArrayLength(ClientFileBackups) - 1 do
    SafeDeleteFile(ClientFileBackups[I].BackupPath);
  if R9ManifestBackupPath <> '' then
    SafeDeleteFile(R9ManifestBackupPath);
  SafeDelTree(TxAppBackupDir);
  SafeDelTree(TxLocalBackupDir);
end;

function TrySnapshotSkillChild(const SkillsRoot, SkillName: String; var List: array of TClientFileBackup): Boolean;
var
  LiveDir, BakDir: String;
  Idx: Integer;
  Rec: TClientFileBackup;
begin
  Result := True;
  LiveDir := SkillsRoot + '\' + SkillName;
  BakDir := SkillsRoot + '\.rook-tx-backup-' + TxGuid + '-' + SkillName;
  Rec.LivePath := LiveDir;
  Rec.BackupPath := BakDir;
  Rec.HadPrior := IsReparsePointPath(LiveDir) or DirExists(LiveDir) or FileExists(LiveDir);
  if Rec.HadPrior then
  begin
    if IsReparsePointPath(LiveDir) then
    begin
      SafeRemoveDirOrReparse(BakDir);
      if not MoveSameVolumeWithRetry(LiveDir, BakDir) then
      begin
        Log('ERROR: failed to move Codex skill reparse point ' + LiveDir + ' -> ' + BakDir);
        Result := False;
        Exit;
      end;
    end
    else if DirExists(LiveDir) then
    begin
      if not CopyDirTree(LiveDir, BakDir) then
      begin
        Log('ERROR: failed to snapshot Codex skill dir ' + LiveDir + ' -> ' + BakDir);
        SafeRemoveDirOrReparse(BakDir);
        Result := False;
        Exit;
      end;
    end
    else
    begin
      if not CopyFile(LiveDir, BakDir, False) then
      begin
        Log('ERROR: failed to snapshot Codex skill file ' + LiveDir + ' -> ' + BakDir);
        SafeDeleteFile(BakDir);
        Result := False;
        Exit;
      end;
    end;
  end;
  Idx := GetArrayLength(List);
  SetArrayLength(List, Idx + 1);
  List[Idx] := Rec;
end;

procedure BeginTransactionSnapshot();
var
  FindRec: TFindRec;
  UninsIdx: Integer;
  V2Key, V2UninsStr, V2Exe, Stem, RetiredNames, CodexSkillsDir, GeminiRoot: String;
  I: Integer;
  SkillList: TArrayOfString;
begin
  TxGuid := NewGuidNoBraces();
  InstallStarted := False;
  Committed := False;
  PostInstallFatalError := False;

  TxNeedR8 := WizardIsComponentSelected('plugins\rhino8');
  TxNeedR9 := WizardIsComponentSelected('plugins\rhino9');
  TxNeedGhM := WizardIsComponentSelected('ghmedia');
  TxNeedMcp := WizardIsComponentSelected('mcp');
  TxNeedChirp := WizardIsComponentSelected('chirp');
  TxNeedKnowledge := WizardIsComponentSelected('knowledge');
  TxNeedClaude := WizardIsComponentSelected('claude');
  TxNeedCodex := WizardIsComponentSelected('codex');
  TxNeedAntigravity := WizardIsComponentSelected('antigravity');
  TxNeedPost := PostInstallSelected();

  TxAppDir := RemoveBackslashUnlessRoot(ExpandFileName(ExpandConstant('{app}')));
  TxLocalRookRoot := GetLocalRookRoot();
  SafeDeleteFile(TxLocalRookRoot + '\logs\ag_mcp_suppressed.flag');
  TxAppBackupDir := TxAppDir + '\.rook-tx-backup-' + TxGuid;
  TxLocalBackupDir := TxLocalRookRoot + '\.tx-backup-' + TxGuid;

  if TxNeedR8 then SafeDelTree(GetR8StageRoot());
  if TxNeedR9 then SafeDelTree(GetR9StageRoot());
  if TxNeedGhM then SafeDelTree(GetGhMStageRoot());

  R8Swapped := False; R9Swapped := False; GhMSwapped := False;
  R8HadPriorLive := False; R9HadPriorLive := False; GhMHadPriorLive := False;
  HadPriorR9Manifest := False;
  R9ManifestBackupPath := '';
  GeminiRoot := GetRookUserProfile() + '\.gemini';
  TxAgPluginLiveDir := GeminiRoot + '\config\plugins\rook';
  TxAgPluginExistedPrior := TxNeedAntigravity and DirExists(TxAgPluginLiveDir);
  TxAgPluginManagedPrior := False;
  TxAgCreatedGeminiDir := not DirExists(GeminiRoot);
  TxAgCreatedGeminiConfigDir := not DirExists(GeminiRoot + '\config');
  TxAgCreatedGeminiPluginsDir := not DirExists(GeminiRoot + '\config\plugins');

  HadPriorRookVenv := DirExists(TxLocalRookRoot + '\venv');
  HadPriorChirpVenv := DirExists(TxAppDir + '\chirp\.venv');
  HadPriorPythonDir := TxNeedMcp and DirExists(TxLocalRookRoot + '\python\cpython-3.11.9');
  MovedPriorPythonDir := False;

  SetArrayLength(AppEntryBackups, 0);
  SetArrayLength(LocalEntryBackups, 0);
  SetArrayLength(ClientFileBackups, 0);
  SetArrayLength(RetiredSkillBackups, 0);
  SetArrayLength(CuratedSkillBackups, 0);

  // Checked read-only snapshot preflight BEFORE setting InstallStarted := True or moving any live paths
  if TxNeedR8 then
  begin
    CaptureRegKeySnapshot(HKCU, GetRookHkcuRhinoRoot() + '\8.0\Plug-Ins\' + ROOK_NATIVE_GUID, R8NativeSnap);
    CaptureRegKeySnapshot(HKCU, GetRookHkcuRhinoRoot() + '\8.0\Plug-Ins\' + ROOK_COMPANION_GUID, R8CompanionSnap);
  end;
  if TxNeedR9 then
  begin
    CaptureRegKeySnapshot(HKCU, GetRookHkcuRhinoRoot() + '\9.0\Plug-Ins\' + ROOK_NATIVE_GUID, R9NativeSnap);
    CaptureRegKeySnapshot(HKCU, GetRookHkcuRhinoRoot() + '\9.0\Plug-Ins\' + ROOK_COMPANION_GUID, R9CompanionSnap);
    R9ManifestBackupPath := GetR9PkgBase() + '\.rook-tx-backup-' + TxGuid + '-manifest.txt.bak';
    HadPriorR9Manifest := FileExists(GetR9PkgBase() + '\manifest.txt');
    if HadPriorR9Manifest then
    begin
      ForceDirectories(GetR9PkgBase());
      if not CopyFile(GetR9PkgBase() + '\manifest.txt', R9ManifestBackupPath, False) then
      begin
        CleanupPreflightScratch();
        RaiseException('Snapshot preflight failed for Rhino 9 manifest.txt.');
      end;
    end;
  end;

  HadPriorRookVenv := DirExists(TxLocalRookRoot + '\venv');
  HadPriorChirpVenv := DirExists(TxAppDir + '\chirp\.venv');

  // Snapshot existing unins*.exe and v2 ARP entry before Inno updates uninstaller/ARP
  SetArrayLength(PriorUninsExes, 0);
  if FindFirst(TxAppDir + '\unins*.exe', FindRec) then
  begin
    try
      repeat
        UninsIdx := GetArrayLength(PriorUninsExes);
        SetArrayLength(PriorUninsExes, UninsIdx + 1);
        PriorUninsExes[UninsIdx] := Lowercase(FindRec.Name);
      until not FindNext(FindRec);
    finally
      FindClose(FindRec);
    end;
  end;

  V2Key := GetRookHkcuUninstallRoot() + '\' + ROOK_V2_APPID_KEY;
  CaptureRegKeySnapshot(HKCU, V2Key, PriorV2UninstallSnap);
  HadPriorV2UninstallKey := PriorV2UninstallSnap.Exists;
  PriorV2UninsStem := '';
  if HadPriorV2UninstallKey and RegQueryStringValue(HKCU, V2Key, 'UninstallString', V2UninsStr) then
  begin
    V2Exe := ParseExePathFromUninstallString(V2UninsStr);
    if (V2Exe <> '') and (CompareText(RemoveBackslashUnlessRoot(ExtractFileDir(V2Exe)), TxAppDir) = 0) then
    begin
      Stem := ChangeFileExt(ExtractFileName(V2Exe), '');
      PriorV2UninsStem := Stem;
      ForceDirectories(TxAppBackupDir + '\unins');
      if FileExists(TxAppDir + '\' + Stem + '.exe') then
      begin
        if not CopyFile(TxAppDir + '\' + Stem + '.exe', TxAppBackupDir + '\unins\' + Stem + '.exe', False) then
        begin
          CleanupPreflightScratch();
          RaiseException('Snapshot preflight failed for uninstaller executable.');
        end;
      end;
      if FileExists(TxAppDir + '\' + Stem + '.dat') then
      begin
        if not CopyFile(TxAppDir + '\' + Stem + '.dat', TxAppBackupDir + '\unins\' + Stem + '.dat', False) then
        begin
          CleanupPreflightScratch();
          RaiseException('Snapshot preflight failed for uninstaller dat file.');
        end;
      end;
      if FileExists(TxAppDir + '\' + Stem + '.msg') then
      begin
        if not CopyFile(TxAppDir + '\' + Stem + '.msg', TxAppBackupDir + '\unins\' + Stem + '.msg', False) then
        begin
          CleanupPreflightScratch();
          RaiseException('Snapshot preflight failed for uninstaller msg file.');
        end;
      end;
    end;
  end;

  // Snapshot ownership & prime pointer via checked CopyFile so live files remain readable until swap
  OwnershipBackupPath := TxAppBackupDir + '\install-ownership.json.bak';
  HadPriorOwnership := FileExists(TxAppDir + '\install-ownership.json');
  if HadPriorOwnership then
  begin
    ForceDirectories(TxAppBackupDir);
    if not CopyFile(TxAppDir + '\install-ownership.json', OwnershipBackupPath, False) then
    begin
      CleanupPreflightScratch();
      RaiseException('Snapshot preflight failed for install-ownership.json.');
    end;
  end;

  PrimePointerBackupPath := TxAppBackupDir + '\prime_current.json.bak';
  HadPriorPrimePointer := FileExists(TxAppDir + '\prime\current.json');
  if HadPriorPrimePointer then
  begin
    ForceDirectories(TxAppBackupDir);
    if not CopyFile(TxAppDir + '\prime\current.json', PrimePointerBackupPath, False) then
    begin
      CleanupPreflightScratch();
      RaiseException('Snapshot preflight failed for prime/current.json.');
    end;
  end;

  HadPriorInstallState := False;
  HadPriorSummary := False;
  if TxNeedPost then
  begin
    HadPriorInstallState := FileExists(TxLocalRookRoot + '\data\install-state.json');
    if HadPriorInstallState then
    begin
      ForceDirectories(TxLocalBackupDir);
      if not CopyFile(TxLocalRookRoot + '\data\install-state.json', TxLocalBackupDir + '\install-state.json.bak', False) then
      begin
        CleanupPreflightScratch();
        RaiseException('Snapshot preflight failed for install-state.json.');
      end;
    end;
    HadPriorSummary := FileExists(TxLocalRookRoot + '\logs\post_install_summary.json');
    if HadPriorSummary then
    begin
      ForceDirectories(TxLocalBackupDir);
      if not CopyFile(TxLocalRookRoot + '\logs\post_install_summary.json', TxLocalBackupDir + '\post_install_summary.json.bak', False) then
      begin
        CleanupPreflightScratch();
        RaiseException('Snapshot preflight failed for post_install_summary.json.');
      end;
    end;

    if TxNeedClaude then
    begin
      if (not TrySnapshotClientFile(GetRookUserProfile() + '\.claude.json', 'claude.json')) or
         (not TrySnapshotClientFile(GetRookUserAppData() + '\Claude\claude_desktop_config.json', 'claude_desktop_config.json')) or
         (not TrySnapshotClientFile(GetRookUserAppData() + '\Claude\claude_desktop_config.json.bak', 'claude_desktop_config.json.bak')) or
         (not TrySnapshotClientFile(TxLocalRookRoot + '\data\client-settings\claude_user.bin', 'claude_user.bin')) or
         (not TrySnapshotClientFile(TxLocalRookRoot + '\data\client-settings\claude_desktop.bin', 'claude_desktop.bin')) then
      begin
        CleanupPreflightScratch();
        RaiseException('Snapshot preflight failed for an existing Claude config or settings file.');
      end;
    end;
    if TxNeedCodex then
    begin
      if (not TrySnapshotClientFile(GetRookUserProfile() + '\.codex\config.toml', 'codex_config.toml')) or
         (not TrySnapshotClientFile(TxLocalRookRoot + '\data\client-settings\codex.bin', 'codex.bin')) then
      begin
        CleanupPreflightScratch();
        RaiseException('Snapshot preflight failed for existing Codex config.toml or settings file.');
      end;
    end;
    if TxNeedAntigravity then
    begin
      if not TrySnapshotClientFile(GeminiRoot + '\config\mcp_config.json', 'gemini_mcp_config.json') then
      begin
        CleanupPreflightScratch();
        RaiseException('Snapshot preflight failed for existing Antigravity mcp_config.json.');
      end;
    end;
    if not TrySnapshotClientFile(TxLocalRookRoot + '\data\client-assets-ownership.json', 'client_assets_ownership.json') then
    begin
      CleanupPreflightScratch();
      RaiseException('Snapshot preflight failed for existing client-assets-ownership.json.');
    end;
  end;

  // Preflight snapshots succeeded; transaction custody begins now
  InstallStarted := True;

  // Snapshot installer-owned {app} files/subpaths on {app}'s own volume (never moving .env, traces, .venv, prime/runtimes)
  if (not TryAddAppEntryBackup('post_install.py', False)) or
     (not TryAddAppEntryBackup('rook_client_config.py', False)) or
     (not TryAddAppEntryBackup('rook_dpapi.py', False)) or
     (not TryAddAppEntryBackup('python_runtime_install.py', False)) or
     (not TryAddAppEntryBackup('process_rebuild_guard.py', False)) or
     (not TryAddAppEntryBackup('LICENSE', False)) or
     (not TryAddAppEntryBackup('THIRD_PARTY_NOTICES.txt', False)) or
     (not TryAddAppEntryBackup('QUICK_START.md', False)) or
     (not TryAddAppEntryBackup('AGENT_SETUP.md', False)) or
     (not TryAddAppEntryBackup('rook-icon.ico', False)) then
    RaiseException('Failed to snapshot installer-owned application files.');
  if TxNeedPost then
  begin
    if not TryAddAppEntryBackup('python_path.txt', False) then
      RaiseException('Failed to snapshot python_path.txt.');
  end;

  if TxNeedMcp then
  begin
    if (not TryAddAppEntryBackup('mcp_server\pyproject.toml', False)) or
       (not TryAddAppEntryBackup('mcp_server\README.md', False)) or
       (not TryAddAppEntryBackup('mcp_server\src\rook', True)) or
       (not TryAddAppEntryBackup('scripts\rook-library', True)) or
       (not TryAddAppEntryBackup('python-wheelhouse', True)) or
       (not TryAddAppEntryBackup('kernel-wheelhouse', True)) or
       (not TryAddAppEntryBackup('requirements-bootstrap-lock.txt', False)) or
       (not TryAddAppEntryBackup('requirements-installer-tools-lock.txt', False)) or
       (not TryAddAppEntryBackup('requirements-rook-lock.txt', False)) or
       (not TryAddAppEntryBackup('requirements-prime-kernel-lock.txt', False)) or
       (not TryAddAppEntryBackup('python-runtime-manifest.json', False)) then
      RaiseException('Failed to snapshot existing Python MCP server files.');
  end;

  if TxNeedChirp then
  begin
    if (not TryAddAppEntryBackup('chirp\pyproject.toml', False)) or
       (not TryAddAppEntryBackup('chirp\src\chirp', True)) or
       (not TryAddAppEntryBackup('requirements-chirp-lock.txt', False)) then
      RaiseException('Failed to snapshot existing Chirp files.');
    if not TxNeedMcp then
    begin
      if (not TryAddAppEntryBackup('python-wheelhouse', True)) or
         (not TryAddAppEntryBackup('requirements-bootstrap-lock.txt', False)) or
         (not TryAddAppEntryBackup('requirements-installer-tools-lock.txt', False)) then
        RaiseException('Failed to snapshot shared Chirp wheelhouse/lock files.');
    end;
  end;

  if TxNeedKnowledge then
  begin
    if (not TryAddAppEntryBackup('knowledge\commands', True)) or
       (not TryAddAppEntryBackup('knowledge\gh', True)) or
       (not TryAddAppEntryBackup('knowledge\gh2', True)) then
      RaiseException('Failed to snapshot knowledge stores.');
  end;

  if TxNeedCodex or TxNeedAntigravity then
  begin
    if not TryAddAppEntryBackup('.agents\skills', True) then
      RaiseException('Failed to snapshot .agents/skills.');
  end;

  // Snapshot {localappdata}\Rook docs & instruction files
  if (not TryAddLocalEntryBackup('CLAUDE.md', False)) or
     (not TryAddLocalEntryBackup('ROOK_CLAUDE_POST_INSTALL.md', False)) or
     (not TryAddLocalEntryBackup('ROOK_CODEX_POST_INSTALL.md', False)) or
     (not TryAddLocalEntryBackup('ROOK_ANTIGRAVITY_POST_INSTALL.md', False)) or
     (not TryAddLocalEntryBackup('docs', True)) then
    RaiseException('Failed to snapshot local Rook documentation files.');
  if TxNeedCodex or TxNeedAntigravity then
  begin
    if not TryAddLocalEntryBackup('AGENTS.md', False) then
      RaiseException('Failed to snapshot local AGENTS.md.');
  end;

  // Snapshot private Python runtime if mcp selected
  PythonDirBackupPath := TxLocalBackupDir + '\python\cpython-3.11.9';
  if HadPriorPythonDir then
  begin
    if not MoveSameVolumeWithRetry(TxLocalRookRoot + '\python\cpython-3.11.9', PythonDirBackupPath) then
      RaiseException('Failed to snapshot private Python runtime directory.');
    MovedPriorPythonDir := True;
  end;

  if TxNeedPost then
  begin
    CodexSkillsDir := GetRookUserProfile() + '\.codex\skills';
    if DirExists(CodexSkillsDir) then
    begin
      if (not TrySnapshotSkillChild(CodexSkillsDir, 'design-road', RetiredSkillBackups)) or
         (not TrySnapshotSkillChild(CodexSkillsDir, 'masterplan-roads', RetiredSkillBackups)) or
         (not TrySnapshotSkillChild(CodexSkillsDir, 'consolidate', RetiredSkillBackups)) then
        RaiseException('Failed to snapshot retired Codex skills before cleanup.');
    end;
  end;

  // Antigravity plugin (~/.gemini/config/plugins/rook): the folder stays in place and only the files
  // Rook writes are backed up, so the user's own files in it are never moved or deleted.
  // Its skills are backed up in ExecuteCommitTransaction, once the new skill list is extracted.
  if TxNeedAntigravity and DirExists(TxAgPluginLiveDir) then
  begin
    if FileExists(TxAgPluginLiveDir + '\.rook-managed.json') then
    begin
      TxAgPluginManagedPrior := True;
      if (not TrySnapshotClientFile(TxAgPluginLiveDir + '\.rook-managed.json', 'rook-managed.json')) or
         (not TrySnapshotClientFile(TxAgPluginLiveDir + '\plugin.json', 'plugin.json')) or
         (not TrySnapshotClientFile(TxAgPluginLiveDir + '\mcp_config.json', 'mcp_config.json')) then
        RaiseException('Failed to back up the existing Rook-managed Antigravity plugin files.');
    end
    else
    begin
      Log('Preserving existing unmanaged Antigravity plugin (missing .rook-managed.json): ' + TxAgPluginLiveDir);
    end;
  end;

  // unused reference suppression
  RetiredNames := '';
  SetArrayLength(SkillList, 0);
  I := GetArrayLength(SkillList);
end;

function WasPreExistingUninsExe(const LowerName: String): Boolean;
var
  I: Integer;
begin
  Result := False;
  for I := 0 to GetArrayLength(PriorUninsExes) - 1 do
  begin
    if PriorUninsExes[I] = LowerName then
    begin
      Result := True;
      Exit;
    end;
  end;
end;

function RestoreSkillList(const List: array of TClientFileBackup): Boolean;
var
  I: Integer;
  TmpOld: String;
begin
  Result := True;
  for I := 0 to GetArrayLength(List) - 1 do
  begin
    if List[I].HadPrior then
    begin
      if IsReparsePointPath(List[I].BackupPath) or DirExists(List[I].BackupPath) then
      begin
        TmpOld := List[I].LivePath + '.rook-rollback-tmp-' + TxGuid;
        if IsReparsePointPath(List[I].LivePath) or DirExists(List[I].LivePath) then
        begin
          SafeRemoveDirOrReparse(TmpOld);
          if not MoveSameVolumeWithRetry(List[I].LivePath, TmpOld) then
          begin
            Log('ERROR: failed to stage live Codex skill before restore (backup retained): ' + List[I].BackupPath);
            Result := False;
            Continue;
          end;
        end
        else if FileExists(List[I].LivePath) then
          SafeDeleteFile(List[I].LivePath);

        if not MoveSameVolumeWithRetry(List[I].BackupPath, List[I].LivePath) then
        begin
          Log('ERROR: failed to restore Codex skill backup (retained): ' + List[I].BackupPath);
          SafeRemoveDirOrReparse(List[I].LivePath);
          if IsReparsePointPath(TmpOld) or DirExists(TmpOld) then
            MoveSameVolumeWithRetry(TmpOld, List[I].LivePath);
          Result := False;
        end
        else
        begin
          if IsReparsePointPath(TmpOld) or DirExists(TmpOld) then
            SafeRemoveDirOrReparse(TmpOld);
        end;
      end
      else if FileExists(List[I].BackupPath) then
      begin
        SafeRemoveDirOrReparse(List[I].LivePath);
        ForceDirectories(ExtractFileDir(List[I].LivePath));
        if not CopyFile(List[I].BackupPath, List[I].LivePath, False) then
        begin
          Log('ERROR: failed to restore Codex skill file backup (retained): ' + List[I].BackupPath);
          Result := False;
        end
        else
          SafeDeleteFile(List[I].BackupPath);
      end
      else
      begin
        Log('ERROR: missing Codex skill backup during rollback: ' + List[I].BackupPath);
        Result := False;
      end;
    end
    else
    begin
      SafeRemoveDirOrReparse(List[I].LivePath);
      SafeRemoveDirOrReparse(List[I].BackupPath);
    end;
  end;
end;

procedure RollbackTransaction();
var
  I: Integer;
  Src, Dst, Stem, FindName, V2Key, GeminiRoot: String;
  FindRec: TFindRec;
  RestoreAllOk: Boolean;
begin
  Log('Rolling back Step 5B installer transaction TxGuid=' + TxGuid);
  RestoreAllOk := True;

  // 1. Restore Rhino 9 manifest.txt if touched
  if TxNeedR9 then
  begin
    if HadPriorR9Manifest then
    begin
      if FileExists(R9ManifestBackupPath) then
      begin
        if not MoveFileReplaceAtomic(R9ManifestBackupPath, GetR9PkgBase() + '\manifest.txt') then
        begin
          Log('ERROR: failed to restore Rhino 9 manifest.txt backup (retained): ' + R9ManifestBackupPath);
          RestoreAllOk := False;
        end;
      end;
    end
    else
      SafeDeleteFile(GetR9PkgBase() + '\manifest.txt');
  end;

  // 2. Restore HKCU plugin keys for selected hosts
  if TxNeedR8 then
  begin
    RestoreRegKeySnapshot(HKCU, R8NativeSnap);
    RestoreRegKeySnapshot(HKCU, R8CompanionSnap);
  end;
  if TxNeedR9 then
  begin
    RestoreRegKeySnapshot(HKCU, R9NativeSnap);
    RestoreRegKeySnapshot(HKCU, R9CompanionSnap);
  end;

  // 3. Restore swapped live plugin/GhMedia directories
  if R8Swapped then
  begin
    SafeDelTree(GetR8LiveDir());
    if R8HadPriorLive and DirExists(GetR8RollbackDir()) then
    begin
      if not MoveSameVolumeWithRetry(GetR8RollbackDir(), GetR8LiveDir()) then
      begin
        Log('ERROR: failed to restore Rhino 8 plugin backup (retained): ' + GetR8RollbackDir());
        RestoreAllOk := False;
      end;
    end;
  end;
  if R9Swapped then
  begin
    SafeDelTree(GetR9LiveDir());
    if R9HadPriorLive and DirExists(GetR9RollbackDir()) then
    begin
      if not MoveSameVolumeWithRetry(GetR9RollbackDir(), GetR9LiveDir()) then
      begin
        Log('ERROR: failed to restore Rhino 9 plugin backup (retained): ' + GetR9RollbackDir());
        RestoreAllOk := False;
      end;
    end;
  end;
  if GhMSwapped then
  begin
    SafeDelTree(GetGhMLiveDir());
    if GhMHadPriorLive and DirExists(GetGhMRollbackDir()) then
    begin
      if not MoveSameVolumeWithRetry(GetGhMRollbackDir(), GetGhMLiveDir()) then
      begin
        Log('ERROR: failed to restore GhMedia backup (retained): ' + GetGhMRollbackDir());
        RestoreAllOk := False;
      end;
    end;
  end;

  // 4. Restore Prime pointer (or delete if first-time promotion)
  if HadPriorPrimePointer then
  begin
    if FileExists(PrimePointerBackupPath) then
    begin
      if not MoveFileReplaceAtomic(PrimePointerBackupPath, TxAppDir + '\prime\current.json') then
      begin
        Log('ERROR: failed to restore Prime pointer backup (retained): ' + PrimePointerBackupPath);
        RestoreAllOk := False;
      end;
    end;
  end
  else
    SafeDeleteFile(TxAppDir + '\prime\current.json');

  // 5. Restore install-ownership.json (or delete if absent prior)
  if HadPriorOwnership then
  begin
    if FileExists(OwnershipBackupPath) then
    begin
      if not MoveFileReplaceAtomic(OwnershipBackupPath, TxAppDir + '\install-ownership.json') then
      begin
        Log('ERROR: failed to restore install-ownership.json backup (retained): ' + OwnershipBackupPath);
        RestoreAllOk := False;
      end;
    end;
  end
  else
    SafeDeleteFile(TxAppDir + '\install-ownership.json');

  // 6. Symmetric venv rollback (rook_venv and chirp_venv)
  if DirExists(TxLocalBackupDir + '\venv') then
  begin
    SafeDelTree(TxLocalRookRoot + '\venv');
    if not MoveSameVolumeWithRetry(TxLocalBackupDir + '\venv', TxLocalRookRoot + '\venv') then
    begin
      Log('ERROR: failed to restore Rook venv backup (retained): ' + TxLocalBackupDir + '\venv');
      RestoreAllOk := False;
    end;
  end
  else if not HadPriorRookVenv then
    SafeDelTree(TxLocalRookRoot + '\venv');

  if DirExists(TxAppDir + '\chirp\.venv.tx-backup-' + TxGuid) then
  begin
    SafeDelTree(TxAppDir + '\chirp\.venv');
    if not MoveSameVolumeWithRetry(TxAppDir + '\chirp\.venv.tx-backup-' + TxGuid, TxAppDir + '\chirp\.venv') then
    begin
      Log('ERROR: failed to restore Chirp venv backup (retained): ' + TxAppDir + '\chirp\.venv.tx-backup-' + TxGuid);
      RestoreAllOk := False;
    end;
  end
  else if not HadPriorChirpVenv then
    SafeDelTree(TxAppDir + '\chirp\.venv');

  // 7. Restore install-state.json, summary, client configs, Antigravity plugin & skills
  if TxNeedPost then
  begin
    if HadPriorInstallState then
    begin
      if FileExists(TxLocalBackupDir + '\install-state.json.bak') then
      begin
        if not MoveFileReplaceAtomic(TxLocalBackupDir + '\install-state.json.bak', TxLocalRookRoot + '\data\install-state.json') then
        begin
          Log('ERROR: failed to restore install-state.json from ' + TxLocalBackupDir + '\install-state.json.bak');
          RestoreAllOk := False;
        end;
      end;
    end
    else
      SafeDeleteFile(TxLocalRookRoot + '\data\install-state.json');

    if HadPriorSummary then
    begin
      if FileExists(TxLocalBackupDir + '\post_install_summary.json.bak') then
      begin
        if not MoveFileReplaceAtomic(TxLocalBackupDir + '\post_install_summary.json.bak', TxLocalRookRoot + '\logs\post_install_summary.json') then
        begin
          Log('ERROR: failed to restore post_install_summary.json from ' + TxLocalBackupDir + '\post_install_summary.json.bak');
          RestoreAllOk := False;
        end;
      end;
    end
    else
      SafeDeleteFile(TxLocalRookRoot + '\logs\post_install_summary.json');

    for I := 0 to GetArrayLength(ClientFileBackups) - 1 do
    begin
      if ClientFileBackups[I].HadPrior then
      begin
        if FileExists(ClientFileBackups[I].BackupPath) then
        begin
          if not MoveFileReplaceAtomic(ClientFileBackups[I].BackupPath, ClientFileBackups[I].LivePath) then
          begin
            Log('ERROR: failed to restore client config backup (retained): ' + ClientFileBackups[I].BackupPath);
            RestoreAllOk := False;
          end;
        end;
      end
      else
      begin
        SafeDeleteFile(ClientFileBackups[I].LivePath);
        SafeDeleteFile(ClientFileBackups[I].BackupPath);
      end;
    end;
    if not RestoreSkillList(CuratedSkillBackups) then
      RestoreAllOk := False;
    if not RestoreSkillList(RetiredSkillBackups) then
      RestoreAllOk := False;
  end;

  if TxNeedAntigravity then
  begin
    if TxAgPluginManagedPrior then
    begin
      // The plugin's files were restored with ClientFileBackups above; drop folders this install added.
      for I := 0 to GetArrayLength(ClientFileBackups) - 1 do
      begin
        if not ClientFileBackups[I].HadPrior then
        begin
          Dst := ExtractFileDir(ClientFileBackups[I].LivePath);
          while StartsWithPathPrefix(Dst, TxAgPluginLiveDir + '\skills') and RemoveDir(Dst) do
            Dst := ExtractFileDir(Dst);
        end;
      end;
      if FileExists(TxLocalRookRoot + '\logs\ag_mcp_suppressed.flag') and
         FileExists(TxAgPluginLiveDir + '\mcp_config.json') then
      begin
        if not SafeDeleteFile(TxAgPluginLiveDir + '\mcp_config.json') then
        begin
          Log('ERROR: failed to keep suppressed Antigravity plugin mcp_config.json removed during rollback.');
          RestoreAllOk := False;
        end
        else
          Log('Preserved suppression of Antigravity plugin mcp_config.json during rollback.');
      end;
    end
    else if not TxAgPluginExistedPrior then
    begin
      // Only remove plugins\rook when this transaction created it fresh (never wipe pre-existing prior or unmanaged plugins).
      if FileExists(TxAgPluginLiveDir + '\.rook-managed.json') then
        SafeDelTree(TxAgPluginLiveDir);
    end;
    SafeDeleteFile(TxLocalRookRoot + '\logs\ag_mcp_suppressed.flag');
    GeminiRoot := GetRookUserProfile() + '\.gemini';
    if TxAgCreatedGeminiPluginsDir then
      RemoveDir(GeminiRoot + '\config\plugins');
    if TxAgCreatedGeminiConfigDir then
      RemoveDir(GeminiRoot + '\config');
    if TxAgCreatedGeminiDir then
      RemoveDir(GeminiRoot);
  end;

  // 8. Restore private Python & {localappdata}\Rook docs & {app} owned subpaths
  if TxNeedMcp then
  begin
    if MovedPriorPythonDir and DirExists(PythonDirBackupPath) then
    begin
      SafeDelTree(TxLocalRookRoot + '\python\cpython-3.11.9');
      if not MoveSameVolumeWithRetry(PythonDirBackupPath, TxLocalRookRoot + '\python\cpython-3.11.9') then
      begin
        Log('ERROR: failed to restore private Python runtime backup (retained): ' + PythonDirBackupPath);
        RestoreAllOk := False;
      end;
    end
    else if not HadPriorPythonDir then
      SafeDelTree(TxLocalRookRoot + '\python\cpython-3.11.9');
  end;

  for I := 0 to GetArrayLength(LocalEntryBackups) - 1 do
  begin
    Dst := TxLocalRookRoot + '\' + LocalEntryBackups[I].RelPath;
    Src := TxLocalBackupDir + '\' + LocalEntryBackups[I].RelPath;
    if LocalEntryBackups[I].HadPrior then
    begin
      if LocalEntryBackups[I].IsDir then SafeDelTree(Dst) else SafeDeleteFile(Dst);
      if not MoveSameVolumeWithRetry(Src, Dst) then
      begin
        Log('ERROR: failed to restore local entry backup (retained): ' + Src);
        RestoreAllOk := False;
      end;
    end
    else
    begin
      if LocalEntryBackups[I].IsDir then SafeDelTree(Dst) else SafeDeleteFile(Dst);
    end;
  end;

  for I := 0 to GetArrayLength(AppEntryBackups) - 1 do
  begin
    Dst := TxAppDir + '\' + AppEntryBackups[I].RelPath;
    Src := TxAppBackupDir + '\' + AppEntryBackups[I].RelPath;
    if AppEntryBackups[I].HadPrior then
    begin
      if AppEntryBackups[I].IsDir then SafeDelTree(Dst) else SafeDeleteFile(Dst);
      if not MoveSameVolumeWithRetry(Src, Dst) then
      begin
        Log('ERROR: failed to restore app entry backup (retained): ' + Src);
        RestoreAllOk := False;
      end;
    end
    else
    begin
      if AppEntryBackups[I].IsDir then SafeDelTree(Dst) else SafeDeleteFile(Dst);
    end;
  end;
  RemoveDir(TxAppDir + '\mcp_server\src');
  RemoveDir(TxAppDir + '\mcp_server');
  RemoveDir(TxAppDir + '\chirp\src');
  RemoveDir(TxAppDir + '\chirp');
  RemoveDir(TxAppDir + '\knowledge');
  RemoveDir(TxAppDir + '\scripts');
  RemoveDir(TxAppDir + '\.agents');

  // 9. Restore or delete v2 uninstaller & ARP entry (preserving 1.8.0's unins000!)
  if FindFirst(TxAppDir + '\unins*.exe', FindRec) then
  begin
    try
      repeat
        FindName := Lowercase(FindRec.Name);
        if not WasPreExistingUninsExe(FindName) then
        begin
          Stem := ChangeFileExt(FindRec.Name, '');
          SafeDeleteFile(TxAppDir + '\' + Stem + '.exe');
          SafeDeleteFile(TxAppDir + '\' + Stem + '.dat');
          SafeDeleteFile(TxAppDir + '\' + Stem + '.msg');
        end;
      until not FindNext(FindRec);
    finally
      FindClose(FindRec);
    end;
  end;

  V2Key := GetRookHkcuUninstallRoot() + '\' + ROOK_V2_APPID_KEY;
  if HadPriorV2UninstallKey then
  begin
    if PriorV2UninsStem <> '' then
    begin
      if FileExists(TxAppBackupDir + '\unins\' + PriorV2UninsStem + '.exe') then
      begin
        if not CopyFile(TxAppBackupDir + '\unins\' + PriorV2UninsStem + '.exe', TxAppDir + '\' + PriorV2UninsStem + '.exe', False) then
        begin
          Log('ERROR: failed to restore uninstaller exe backup (retained): ' + PriorV2UninsStem + '.exe');
          RestoreAllOk := False;
        end;
      end;
      if FileExists(TxAppBackupDir + '\unins\' + PriorV2UninsStem + '.dat') then
      begin
        if not CopyFile(TxAppBackupDir + '\unins\' + PriorV2UninsStem + '.dat', TxAppDir + '\' + PriorV2UninsStem + '.dat', False) then
        begin
          Log('ERROR: failed to restore uninstaller dat backup (retained): ' + PriorV2UninsStem + '.dat');
          RestoreAllOk := False;
        end;
      end;
      if FileExists(TxAppBackupDir + '\unins\' + PriorV2UninsStem + '.msg') then
      begin
        if not CopyFile(TxAppBackupDir + '\unins\' + PriorV2UninsStem + '.msg', TxAppDir + '\' + PriorV2UninsStem + '.msg', False) then
        begin
          Log('ERROR: failed to restore uninstaller msg backup (retained): ' + PriorV2UninsStem + '.msg');
          RestoreAllOk := False;
        end;
      end;
    end;
    RestoreRegKeySnapshot(HKCU, PriorV2UninstallSnap);
  end
  else
  begin
    RegDeleteKeyIncludingSubkeys(HKCU, V2Key);
  end;

  // 10. Clean up stage, PrimeIncomingDir & backup scratch directories
  if (PrimeIncomingDir <> '') and DirExists(PrimeIncomingDir) then
    SafeDelTree(PrimeIncomingDir);
  SafeDelTree(GetR8StageRoot());
  SafeDelTree(GetR9StageRoot());
  SafeDelTree(GetGhMStageRoot());
  if RestoreAllOk then
  begin
    if R9ManifestBackupPath <> '' then
      SafeDeleteFile(R9ManifestBackupPath);
    SafeDelTree(TxAppBackupDir);
    SafeDelTree(TxLocalBackupDir);
  end
  else
  begin
    Log('WARNING: retaining rollback backup directory because one or more restores failed: ' + TxAppBackupDir + ' ; ' + TxLocalBackupDir);
  end;
end;

function WriteOwnershipFileAtomic(): Boolean;
var
  OwnershipPath, TmpPath, JsonContent: String;
  Prior, Next: TOwnershipFile;
  HasPrior, R8Det, R9Det, IsLegacyCarryover: Boolean;
  NFile, CFile: String;
  NOwned, COwned, BothAbsent: Boolean;
begin
  Result := False;
#ifdef ROOK_TEST_HARNESS
  if GetRookTestFault() = 'fail-ownership' then
  begin
    Log('ROOK_TEST_HARNESS: forced WriteOwnershipFileAtomic failure.');
    Exit;
  end;
#endif
  OwnershipPath := TxAppDir + '\install-ownership.json';
  HasPrior := LoadOwnershipFile(OwnershipPath, Prior);
  InitEmptyOwnership(Next);
  Next.SchemaVersion := 2;
  Next.AppId := ROOK_V2_APPID;
  Next.AppVersion := GetAppVersionStr();
  Next.UpdatedUtc := GetUtcIsoTimestamp();

  R8Det := Rhino8Installed();
  R9Det := Rhino9Installed();

  // Rhino 8 custody
  if TxNeedR8 then
  begin
    Next.Rhino8.Installed := True;
    Next.Rhino8.DeclinedByUser := False;
    Next.Rhino8.Selected := True;
    Next.Rhino8.ActiveVersion := GetAppVersionStr();
    Next.Rhino8.InstalledPath := GetR8LiveDir();
  end
  else if HasPrior and Prior.Rhino8.Installed and DirExists(Prior.Rhino8.InstalledPath) then
  begin
    Next.Rhino8 := Prior.Rhino8;
    Next.Rhino8.Selected := False;
  end
  else
  begin
    IsLegacyCarryover := False;
    if (not HasPrior) and IsLegacy180InAppDir(TxAppDir) and FileExists(GetR8LiveDir() + '\RookNative.rhp') then
    begin
      NFile := ''; CFile := '';
      RegQueryStringValue(HKCU, GetRookHkcuRhinoRoot() + '\8.0\Plug-Ins\' + ROOK_NATIVE_GUID + '\PlugIn', 'FileName', NFile);
      RegQueryStringValue(HKCU, GetRookHkcuRhinoRoot() + '\8.0\Plug-Ins\' + ROOK_COMPANION_GUID + '\PlugIn', 'FileName', CFile);
      NOwned := (Trim(NFile) <> '') and StartsWithPathPrefix(NFile, GetR8LiveDir());
      COwned := (Trim(CFile) <> '') and StartsWithPathPrefix(CFile, GetR8LiveDir());
      BothAbsent := (Trim(NFile) = '') and (Trim(CFile) = '');
      if NOwned or COwned or BothAbsent then
        IsLegacyCarryover := True;
    end;
    if IsLegacyCarryover then
    begin
      Next.Rhino8.Installed := True;
      Next.Rhino8.DeclinedByUser := False;
      Next.Rhino8.Selected := False;
      Next.Rhino8.ActiveVersion := '1.8.0';
      Next.Rhino8.InstalledPath := GetR8LiveDir();
    end
    else if R8Det then
    begin
      Next.Rhino8.Installed := False;
      Next.Rhino8.DeclinedByUser := True;
      Next.Rhino8.Selected := False;
    end
    else if HasPrior then
    begin
      Next.Rhino8.Installed := False;
      Next.Rhino8.DeclinedByUser := Prior.Rhino8.DeclinedByUser;
      Next.Rhino8.Selected := False;
    end;
  end;

  // Rhino 9 custody
  if TxNeedR9 then
  begin
    Next.Rhino9.Installed := True;
    Next.Rhino9.DeclinedByUser := False;
    Next.Rhino9.Selected := True;
    Next.Rhino9.ActiveVersion := GetAppVersionStr();
    Next.Rhino9.InstalledPath := GetR9LiveDir();
  end
  else if HasPrior and Prior.Rhino9.Installed and DirExists(Prior.Rhino9.InstalledPath) then
  begin
    Next.Rhino9 := Prior.Rhino9;
    Next.Rhino9.Selected := False;
  end
  else if R9Det then
  begin
    Next.Rhino9.Installed := False;
    Next.Rhino9.DeclinedByUser := True;
    Next.Rhino9.Selected := False;
  end
  else if HasPrior then
  begin
    Next.Rhino9.Installed := False;
    Next.Rhino9.DeclinedByUser := Prior.Rhino9.DeclinedByUser;
    Next.Rhino9.Selected := False;
  end;

  // GhMedia custody
  if TxNeedGhM then
  begin
    Next.GhMedia.Installed := True;
    Next.GhMedia.DeclinedByUser := False;
    Next.GhMedia.Selected := True;
    Next.GhMedia.ActiveVersion := GetAppVersionStr();
    Next.GhMedia.InstalledPath := GetGhMLiveDir();
  end
  else if HasPrior and Prior.GhMedia.Installed and DirExists(Prior.GhMedia.InstalledPath) then
  begin
    Next.GhMedia := Prior.GhMedia;
    Next.GhMedia.Selected := False;
  end
  else if R8Det or R9Det then
  begin
    Next.GhMedia.Installed := False;
    Next.GhMedia.DeclinedByUser := True;
    Next.GhMedia.Selected := False;
  end
  else if HasPrior then
  begin
    Next.GhMedia.Installed := False;
    Next.GhMedia.DeclinedByUser := Prior.GhMedia.DeclinedByUser;
    Next.GhMedia.Selected := False;
  end;

  JsonContent := SerializeOwnershipJson(Next);
  TmpPath := OwnershipPath + '.tmp-' + TxGuid;
  if not WriteTextUtf8NoBomAtomic(TmpPath, JsonContent) then
    Exit;
  Result := MoveFileReplaceAtomic(TmpPath, OwnershipPath);
  if not Result then
    SafeDeleteFile(TmpPath);
end;

function IsPathReferencedByLiveHkcu9(const DirPath: String): Boolean;
var
  FN: String;
begin
  Result := False;
  if RegQueryStringValue(HKCU, GetRookHkcuRhinoRoot() + '\9.0\Plug-Ins\' + ROOK_NATIVE_GUID + '\PlugIn', 'FileName', FN) then
  begin
    if (Trim(FN) <> '') and StartsWithPathPrefix(FN, DirPath) then
    begin
      Result := True;
      Exit;
    end;
  end;
  if RegQueryStringValue(HKCU, GetRookHkcuRhinoRoot() + '\9.0\Plug-Ins\' + ROOK_COMPANION_GUID + '\PlugIn', 'FileName', FN) then
  begin
    if (Trim(FN) <> '') and StartsWithPathPrefix(FN, DirPath) then
    begin
      Result := True;
      Exit;
    end;
  end;
end;

procedure PruneOldRhino9OwnedVersions();
var
  PkgBase, CandidateDir: String;
  FindRec: TFindRec;
begin
  PkgBase := GetR9PkgBase();
  if not DirExists(PkgBase) then
    Exit;
  if FindFirst(PkgBase + '\*', FindRec) then
  begin
    try
      repeat
        if (FindRec.Name <> '.') and (FindRec.Name <> '..') and
           ((FindRec.Attributes and FILE_ATTRIBUTE_DIRECTORY) <> 0) and
           (CompareText(FindRec.Name, GetAppVersionStr()) <> 0) then
        begin
          CandidateDir := PkgBase + '\' + FindRec.Name;
          if IsBringfireRhino9PackageDir(CandidateDir) and (not IsPathReferencedByLiveHkcu9(CandidateDir)) then
          begin
            Log('Pruning superseded Rhino 9 Rook version: ' + CandidateDir);
            SafeDelTree(CandidateDir);
          end;
        end;
      until not FindNext(FindRec);
    finally
      FindClose(FindRec);
    end;
  end;
end;

procedure RetireLegacy180Install();
var
  LegacyKey, UninsStr, LegacyExe, SelfUninsExe, Stem: String;
begin
  LegacyKey := GetRookHkcuUninstallRoot() + '\' + ROOK_LEGACY_180_APPID_KEY;
  if not RegQueryStringValue(HKCU, LegacyKey, 'UninstallString', UninsStr) then
    Exit;
  LegacyExe := ParseExePathFromUninstallString(UninsStr);
  if LegacyExe = '' then
    Exit;
  if CompareText(RemoveBackslashUnlessRoot(ExtractFileDir(LegacyExe)), TxAppDir) <> 0 then
  begin
    Log('Legacy 1.8.0 lives outside current {app}; leaving ARP key and files untouched: ' + LegacyExe);
    Exit;
  end;
  CanonicalizeWinPath(ExpandConstant('{uninstallexe}'), SelfUninsExe);
  if (SelfUninsExe <> '') and (CompareText(LegacyExe, SelfUninsExe) = 0) then
  begin
    Log('Legacy 1.8.0 UninstallString matches current uninstaller; skipping file deletion.');
    Exit;
  end;

  if RegDeleteKeyIncludingSubkeys(HKCU, LegacyKey) then
    Log('Retired legacy 1.8.0 uninstall key: ' + LegacyKey)
  else
    Log('WARNING: failed to delete legacy 1.8.0 uninstall key: ' + LegacyKey);

  Stem := ChangeFileExt(ExtractFileName(LegacyExe), '');
  if Stem <> '' then
  begin
    if not SafeDeleteFile(TxAppDir + '\' + Stem + '.exe') then
      Log('WARNING: could not delete legacy uninstaller exe: ' + TxAppDir + '\' + Stem + '.exe');
    if not SafeDeleteFile(TxAppDir + '\' + Stem + '.dat') then
      Log('WARNING: could not delete legacy uninstaller dat: ' + TxAppDir + '\' + Stem + '.dat');
    SafeDeleteFile(TxAppDir + '\' + Stem + '.msg');
  end;
end;

procedure CleanupPostCommitBackups();
var
  I: Integer;
begin
  if TxNeedR8 then SafeDelTree(GetR8RollbackDir());
  if TxNeedR9 then SafeDelTree(GetR9RollbackDir());
  if TxNeedGhM then SafeDelTree(GetGhMRollbackDir());
  SafeDelTree(GetR8StageRoot());
  SafeDelTree(GetR9StageRoot());
  SafeDelTree(GetGhMStageRoot());
  if (PrimeIncomingDir <> '') and DirExists(PrimeIncomingDir) then
    SafeDelTree(PrimeIncomingDir);
  SafeDelTree(TxAppDir + '\chirp\.venv.tx-backup-' + TxGuid);
  if R9ManifestBackupPath <> '' then
    SafeDeleteFile(R9ManifestBackupPath);
  SafeDelTree(TxAppBackupDir);
  SafeDelTree(TxLocalBackupDir);
  for I := 0 to GetArrayLength(ClientFileBackups) - 1 do
    SafeDeleteFile(ClientFileBackups[I].BackupPath);
  SafeDeleteFile(TxLocalRookRoot + '\logs\ag_mcp_suppressed.flag');
  for I := 0 to GetArrayLength(RetiredSkillBackups) - 1 do
    SafeRemoveDirOrReparse(RetiredSkillBackups[I].BackupPath);
  for I := 0 to GetArrayLength(CuratedSkillBackups) - 1 do
    SafeRemoveDirOrReparse(CuratedSkillBackups[I].BackupPath);
end;

procedure RecordPrivatePythonPath();
begin
  SaveStringToFile(
    TxAppDir + '\python_path.txt',
    GetBundledPythonExe(),
    False);
end;

procedure ExecuteCommitTransaction();
var
  ConflictMsg, Reason, ManifestYml, CodexSkillsDir: String;
  R8Live, R9Live, GhMLive: String;
  FindRec: TFindRec;
begin
  RookPreflightResweepEnabled := False;

  try
    if TxNeedPost then
      RecordPrivatePythonPath();

    // Re-check foreign/rook2 registration before mutating
    if TxNeedR8 and (not CheckHostForeignRegistration('8.0', TxAppDir, ConflictMsg)) then
    begin
      Log('ssPostInstall preflight failed (8.0): ' + ConflictMsg);
      RaiseException(ConflictMsg);
    end;
    if TxNeedR9 and (not CheckHostForeignRegistration('9.0', TxAppDir, ConflictMsg)) then
    begin
      Log('ssPostInstall preflight failed (9.0): ' + ConflictMsg);
      RaiseException(ConflictMsg);
    end;

    // Snapshot curated Codex skills AFTER [Files] extracted new {app}\.agents\skills, BEFORE post_install.py
    if TxNeedPost and TxNeedCodex and DirExists(TxAppDir + '\.agents\skills') then
    begin
      CodexSkillsDir := GetRookUserProfile() + '\.codex\skills';
      if FindFirst(TxAppDir + '\.agents\skills\*', FindRec) then
      begin
        try
          repeat
            if (FindRec.Name <> '.') and (FindRec.Name <> '..') then
            begin
              if not TrySnapshotSkillChild(CodexSkillsDir, FindRec.Name, CuratedSkillBackups) then
                RaiseException('Failed to snapshot existing Codex skill: ' + FindRec.Name);
            end;
          until not FindNext(FindRec);
        finally
          FindClose(FindRec);
        end;
      end;
    end;

    // Same for the Antigravity plugin's Rook skills, file by file so the user's files there are not involved.
    if TxNeedPost and TxAgPluginManagedPrior then
    begin
      if not TrySnapshotCounterparts(TxAppDir + '\.agents\skills', TxAgPluginLiveDir + '\skills') then
        RaiseException('Failed to back up the existing Antigravity plugin skills.');
    end;

    // Write manifest.yml into Rhino 9 stage (manifest.txt + HKCU keys already snapshotted in BeginTransactionSnapshot)
    if TxNeedR9 then
    begin
      ManifestYml :=
        'name: Rook' + #10 +
        'version: ' + GetAppVersionStr() + #10 +
        'authors:' + #10 +
        '- Bringfire' + #10 +
        'description: Rook + Grasshopper 2 AI Bridge for Rhino 9' + #10;
      if not WriteTextUtf8NoBomAtomic(GetR9StageDir() + '\manifest.yml', ManifestYml) then
        RaiseException('Failed to write Rhino 9 manifest.yml into stage.');
    end;

    // Step 2: Run post_install.py pre-swap (writes RookChatService.json to stage only)
    if TxNeedPost then
    begin
      if not RunPostInstallSetup() then
        RaiseException('Rook post-install setup failed.');
    end;

    // Step 3: Pre-swap candidate completeness & purity check (covers pluginsonly too)
    if TxNeedR8 then
    begin
      if not VerifyRhino8DirCompleteness(GetR8StageDir(), TxNeedPost, Reason) then
        RaiseException(Reason);
    end;
    if TxNeedR9 then
    begin
      if not VerifyRhino9DirCompleteness(GetR9StageDir(), TxNeedPost, Reason) then
        RaiseException(Reason);
    end;
    if TxNeedGhM then
    begin
      if not VerifyGhMediaDirCompleteness(GetGhMStageDir(), Reason) then
        RaiseException(Reason);
    end;
    if TxNeedKnowledge then
    begin
      if not FileExists(TxAppDir + '\knowledge\gh2\manifest.json') then
        RaiseException('Knowledge store verification failed: missing knowledge\gh2\manifest.json');
    end;

    // Step 4: Same-volume atomic swaps + HKCU commit + manifest.txt
    if TxNeedR8 then
    begin
      R8Live := GetR8LiveDir();
      R8HadPriorLive := DirExists(R8Live);
      if R8HadPriorLive then
      begin
        if not MoveSameVolumeWithRetry(R8Live, GetR8RollbackDir()) then
          RaiseException('Could not move existing Rhino 8 plugin folder to rollback backup.');
        R8Swapped := True;
      end;
      if not MoveSameVolumeWithRetry(GetR8StageDir(), R8Live) then
        RaiseException('Could not swap staged Rhino 8 payload into live directory.');
      R8Swapped := True;
      if not WriteHostPluginRegistry('8.0', R8Live + '\RookNative.rhp', R8Live + '\net8.0\Rook.rhp') then
        RaiseException('Failed to write Rhino 8 HKCU plugin registry keys.');
    end;

    if TxNeedR9 then
    begin
      R9Live := GetR9LiveDir();
      R9HadPriorLive := DirExists(R9Live);
      if R9HadPriorLive then
      begin
        if not MoveSameVolumeWithRetry(R9Live, GetR9RollbackDir()) then
          RaiseException('Could not move existing Rhino 9 package folder to rollback backup.');
        R9Swapped := True;
      end;
      if not MoveSameVolumeWithRetry(GetR9StageDir(), R9Live) then
        RaiseException('Could not swap staged Rhino 9 payload into live package directory.');
      R9Swapped := True;
      if not WriteHostPluginRegistry('9.0', R9Live + '\RookNative.rhp', R9Live + '\net8.0\Rook.rhp') then
        RaiseException('Failed to write Rhino 9 HKCU plugin registry keys.');
      if not WriteTextUtf8NoBomAtomic(GetR9PkgBase() + '\manifest.txt', GetAppVersionStr() + #10) then
        RaiseException('Failed to write Rhino 9 manifest.txt pointer.');
    end;

    if TxNeedGhM then
    begin
      GhMLive := GetGhMLiveDir();
      GhMHadPriorLive := DirExists(GhMLive);
      if GhMHadPriorLive then
      begin
        if not MoveSameVolumeWithRetry(GhMLive, GetGhMRollbackDir()) then
          RaiseException('Could not move existing Rook.GhMedia folder to rollback backup.');
        GhMSwapped := True;
      end;
      if not MoveSameVolumeWithRetry(GetGhMStageDir(), GhMLive) then
        RaiseException('Could not swap staged Rook.GhMedia payload into live folder.');
      GhMSwapped := True;
    end;

    // Step 5: Steady-state verification while rollback backups remain intact
    if not VerifyRhinoPluginInstall() then
      RaiseException('Rook copied the plug-in files, but Rhino registration verification failed.');

    if TxNeedPost then
    begin
      if not RunPostInstallVerifyOnly() then
        RaiseException('Post-commit steady-state doctor verification failed.');
    end;

    // Step 6: Atomic ownership v2 write INSIDE transaction before discarding backups
    if not WriteOwnershipFileAtomic() then
      RaiseException('Failed to persist install-ownership.json atomically.');

    Committed := True;
  except
    RollbackTransaction();
    PostInstallFatalError := True;
    if not WizardSilent then
      MsgBox(
        'Rook installation failed verification and was cleanly rolled back to its previous state.' + #13#10 + #13#10 +
        GetExceptionMessage() + #13#10 + #13#10 +
        'Run the installer again as the same Windows user who runs Rhino/Revit after closing Rhino/Revit.',
        mbCriticalError, MB_OK);
    Abort;
  end;

  // Step 8: Post-commit cleanup & legacy 1.8.0 retirement (only after Committed = True)
  CleanupPostCommitBackups();
  if TxNeedR9 then
    PruneOldRhino9OwnedVersions();
  RetireLegacy180Install();
  RunPostCommitGh2KnowledgePrebuild();
  Log('Rook Rhino plugin registration verified for current Windows user. Restart Rhino after installation.');
end;

// ---------------------------------------------------------------------------
// Single Uninstall Authority (Pure Pascal Script + Python MCP Cleanup)
// ---------------------------------------------------------------------------

function TargetPathContainsPreservedLiveRegistration(const HostRegVersion, TargetDir: String): Boolean;
var
  Guids: array[0..1] of String;
  I: Integer;
  FN: String;
begin
  Result := False;
  Guids[0] := ROOK_NATIVE_GUID;
  Guids[1] := ROOK_COMPANION_GUID;
  for I := 0 to 1 do
  begin
    if RegQueryStringValue(HKCU, GetRookHkcuRhinoRoot() + '\' + HostRegVersion + '\Plug-Ins\' + Guids[I] + '\PlugIn', 'FileName', FN) then
    begin
      if (Trim(FN) <> '') and StartsWithPathPrefix(FN, TargetDir) then
      begin
        Result := True;
        Exit;
      end;
    end;
  end;
end;

procedure UninstallHostTarget(const HostRegVersion: String; const Target: TTargetOwnership; const AllowedRootPrefix: String);
var
  Guids: array[0..1] of String;
  I: Integer;
  BaseKey, FN, NormFN, NormTarget: String;
begin
  if not Target.Installed then
    Exit;
  if not CanonicalizeWinPath(Target.InstalledPath, NormTarget) then
    Exit;

  // Re-check live PlugIn\FileName right before deleting any GUID; preserve rook2/custom reassignments
  if (HostRegVersion = '8.0') or (HostRegVersion = '9.0') then
  begin
    Guids[0] := ROOK_NATIVE_GUID;
    Guids[1] := ROOK_COMPANION_GUID;
    for I := 0 to 1 do
    begin
      BaseKey := GetRookHkcuRhinoRoot() + '\' + HostRegVersion + '\Plug-Ins\' + Guids[I];
      if RegQueryStringValue(HKCU, BaseKey + '\PlugIn', 'FileName', FN) and (Trim(FN) <> '') then
      begin
        if CanonicalizeWinPath(FN, NormFN) and StartsWithPathPrefix(NormFN, NormTarget) and EndsWithPluginBinaryName(NormFN) then
          RegDeleteKeyIncludingSubkeys(HKCU, BaseKey);
      end
      else if RegKeyExists(HKCU, BaseKey) then
      begin
        RegDeleteKeyIncludingSubkeys(HKCU, BaseKey);
      end;
    end;
  end;

  if StartsWithPathPrefix(NormTarget, AllowedRootPrefix) then
  begin
    if ((HostRegVersion <> '8.0') and (HostRegVersion <> '9.0')) or
       (not TargetPathContainsPreservedLiveRegistration(HostRegVersion, NormTarget)) then
    begin
      SafeDelTree(NormTarget);
    end;
  end;
end;

procedure RunOwnedUninstallCleanup();
var
  AppDir, OwnershipPath, ManifestTxt, Reason, PythonExe, PythonPathFile: String;
  Ownership: TOwnershipFile;
  Lines: TArrayOfString;
  ResultCode: Integer;
begin
  AppDir := RemoveBackslashUnlessRoot(ExpandFileName(ExpandConstant('{app}')));
  OwnershipPath := AppDir + '\install-ownership.json';

  if LoadOwnershipFile(OwnershipPath, Ownership) then
  begin
    UninstallHostTarget('8.0', Ownership.Rhino8, GetRookUserAppData() + '\McNeel\Rhinoceros');
    UninstallHostTarget('9.0', Ownership.Rhino9, GetRookUserAppData() + '\McNeel\Rhinoceros');
    UninstallHostTarget('', Ownership.GhMedia, GetRookUserAppData() + '\Grasshopper\Libraries');

    if Ownership.Rhino9.Installed then
    begin
      if ReadTextUtf8File(GetR9PkgBase() + '\manifest.txt', ManifestTxt) then
      begin
        ManifestTxt := Trim(ManifestTxt);
        if ValidatePackageVersionSegment(ManifestTxt, Reason) and
           (CompareText(ManifestTxt, Ownership.Rhino9.ActiveVersion) = 0) then
          SafeDeleteFile(GetR9PkgBase() + '\manifest.txt');
      end;
      RemoveDir(GetR9PkgBase());
    end;
  end;

  PythonExe := GetBundledPythonExe();
  PythonPathFile := AppDir + '\python_path.txt';
  if LoadStringsFromFile(PythonPathFile, Lines) then
  begin
    if (GetArrayLength(Lines) > 0) and (Trim(Lines[0]) <> '') then
      PythonExe := Trim(Lines[0]);
  end;

  if FileExists(PythonExe) and FileExists(AppDir + '\post_install.py') then
  begin
    Exec(
      PythonExe,
      '"' + AppDir + '\post_install.py" --uninstall --runtime-root "' + GetLocalRookRoot() + '"',
      '',
      SW_HIDE,
      ewWaitUntilTerminated,
      ResultCode);
  end;
end;

// ---------------------------------------------------------------------------
// Setup & Uninstall Lifecycle Hooks
// ---------------------------------------------------------------------------

function InitializeSetup(): Boolean;
var
  VerReason: String;
begin
  Result := True;
  InstallStarted := False;
  Committed := False;
  PostInstallFatalError := False;
  UserTouchedComponents := False;
  LastEvaluatedAppDir := '';

  if not ValidatePackageVersionSegment(GetAppVersionStr(), VerReason) then
  begin
    if not WizardSilent then
      MsgBox('Invalid Rook installer version segment: ' + VerReason, mbCriticalError, MB_OK);
    Result := False;
    Exit;
  end;

  if not WizardSilent then
  begin
    if (not Rhino8Installed()) and (not Rhino9Installed()) then
    begin
      if MsgBox(
        'Neither Rhino 8 nor Rhino 9 was detected on this system.' + #13#10 + #13#10 +
        'Rook plugins require Rhino 8 or Rhino 9 to function (MCP-only installs work without Rhino). Continue anyway?',
        mbConfirmation, MB_YESNO) = IDNO then
      begin
        Result := False;
        Exit;
      end;
    end;

    MsgBox(
      'Rook installs Rhino plug-ins for the current Windows user only.' + #13#10 + #13#10 +
      'If an administrator installs Rook for someone else, Rhino will not see the plug-ins in that user profile.' + #13#10 + #13#10 +
      'Run this installer as the same Windows user who runs Rhino/Revit.',
      mbInformation, MB_OK);
  end;
end;

procedure InitializeWizard();
var
  CliComponents, CliType, InitialAppDir: String;
begin
  if FinalizingRookPage = nil then
  begin
    FinalizingRookPage :=
      CreateOutputMarqueeProgressPage(
        'Finalizing Rook',
        'First-time setup can take 10-12 minutes. The installer is still working.');
  end;

  if WizardForm.ComponentsList <> nil then
  begin
    PrevComponentsListOnClickCheck := WizardForm.ComponentsList.OnClickCheck;
    WizardForm.ComponentsList.OnClickCheck := @OnComponentsListClickCheck;
  end;
  if WizardForm.TypesCombo <> nil then
  begin
    PrevTypesComboOnChange := WizardForm.TypesCombo.OnChange;
    WizardForm.TypesCombo.OnChange := @OnTypesComboOnChange;
  end;

  ParseCliSelectionFlags(CliComponents, CliType);
  if HasCliComponents and (not HasCliType) then
    ExpandLegacyBarePluginsCli(CliComponents)
  else if (not HasCliComponents) and (not HasCliType) then
  begin
    InitialAppDir := RemoveBackslashUnlessRoot(ExpandFileName(WizardDirValue));
    ApplyDefaultPluginSelectionForAppDir(InitialAppDir);
  end;
end;

procedure CurPageChanged(CurPageID: Integer);
var
  CurrentDir: String;
begin
  if CurPageID = wpSelectComponents then
  begin
    if (not HasCliComponents) and (not HasCliType) and (not UserTouchedComponents) then
    begin
      CurrentDir := RemoveBackslashUnlessRoot(ExpandFileName(WizardDirValue));
      if CompareText(CurrentDir, LastEvaluatedAppDir) <> 0 then
        ApplyDefaultPluginSelectionForAppDir(CurrentDir);
    end;
  end;
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  VerReason, AppDir, ConflictMsg: String;
  NeedR8, NeedR9, NeedGhM, AnySelected: Boolean;
begin
  Result := '';

  if not ValidatePackageVersionSegment(GetAppVersionStr(), VerReason) then
  begin
    Result := 'Invalid package version "' + GetAppVersionStr() + '": ' + VerReason;
    Exit;
  end;

  if (WizardIsComponentSelected('chirp') or WizardIsComponentSelected('claude') or WizardIsComponentSelected('codex') or WizardIsComponentSelected('antigravity')) and (not WizardIsComponentSelected('mcp')) then
  begin
    Result := 'The Claude, Codex, Antigravity, and Chirp options require the "Python MCP Server" component.' + #13#10 + #13#10 + 'Go back and enable "Python MCP Server", or uncheck the dependent options.';
    Exit;
  end;

  NeedR8 := WizardIsComponentSelected('plugins\rhino8');
  NeedR9 := WizardIsComponentSelected('plugins\rhino9');
  NeedGhM := WizardIsComponentSelected('ghmedia');

  AnySelected :=
    NeedR8 or NeedR9 or NeedGhM or
    WizardIsComponentSelected('mcp') or
    WizardIsComponentSelected('chirp') or
    WizardIsComponentSelected('knowledge') or
    WizardIsComponentSelected('claude') or
    WizardIsComponentSelected('codex') or
    WizardIsComponentSelected('antigravity');
  if not AnySelected then
  begin
    Result := 'Select at least one Rook component to install.';
    Exit;
  end;

  if NeedR8 or NeedR9 or NeedGhM then
  begin
    if IsProcessRunning('Rhino.exe') or IsProcessRunning('Rhinoceros.exe') then
    begin
      Result :=
        'Close Rhino, Rhino.Inside.Revit, and Revit before installing Rook.' + #13#10 + #13#10 +
        'Rhino reads plug-in registry registration at startup. Installing while Rhino is running can leave this session unaware of Rook until restarted.';
      Exit;
    end;
  end;

  if NeedR8 or NeedGhM then
  begin
    if IsProcessRunning('Revit.exe') then
    begin
      Result :=
        'Close Rhino, Rhino.Inside.Revit, and Revit before installing Rook.' + #13#10 + #13#10 +
        'Revit/Rhino.Inside.Revit locks Rhino 8 and Grasshopper assemblies while running.';
      Exit;
    end;
  end;

  AppDir := RemoveBackslashUnlessRoot(ExpandFileName(ExpandConstant('{app}')));
  if NeedR8 and (not CheckHostForeignRegistration('8.0', AppDir, ConflictMsg)) then
  begin
    Result := ConflictMsg;
    Exit;
  end;
  if NeedR9 and (not CheckHostForeignRegistration('9.0', AppDir, ConflictMsg)) then
  begin
    Result := ConflictMsg;
    Exit;
  end;

  if PostInstallSelected() then
  begin
    if not RunRookProcessPreflight(Result) then
      Exit;
  end;
end;

procedure CurStepChanged(CurStep: TSetupStep);
begin
  if CurStep = ssInstall then
  begin
    BeginTransactionSnapshot();
  end
  else if CurStep = ssPostInstall then
  begin
#ifdef ROOK_TEST_HARNESS
    // Mirror Inno's v2 ARP key into the isolated test HKCU uninstall root (since harness uses CreateUninstallRegKey=no)
    RegWriteStringValue(
      HKCU,
      GetRookHkcuUninstallRoot() + '\' + ROOK_V2_APPID_KEY,
      'UninstallString',
      '"' + ExpandConstant('{uninstallexe}') + '"');
    RegWriteStringValue(
      HKCU,
      GetRookHkcuUninstallRoot() + '\' + ROOK_V2_APPID_KEY,
      'DisplayVersion',
      GetAppVersionStr());

    if GetRookTestFault() = 'fail-extract' then
    begin
      RollbackTransaction();
      PostInstallFatalError := True;
      Abort;
    end;
#endif
    ExecuteCommitTransaction();
  end;
end;

procedure DeinitializeSetup();
begin
  if InstallStarted and (not Committed) and (not PostInstallFatalError) then
    RollbackTransaction();
end;

function ShouldSkipPage(PageID: Integer): Boolean;
begin
  Result := (PageID = wpFinished) and PostInstallFatalError;
end;

function NeedRestart(): Boolean;
begin
  Result := False;
end;

function GetCustomSetupExitCode(): Integer;
begin
  if PostInstallFatalError then
    Result := 1
  else
    Result := 0;
end;

procedure CurInstallProgressChanged(CurProgress, MaxProgress: Integer);
var
  CurrentTick: Cardinal;
  ResultCode: Integer;
  ResweepOk: Boolean;
  FailureMessage: String;
begin
  if not RookPreflightResweepEnabled then
    Exit;

  if RookPreflightHelperPath = '' then
    Exit;

  CurrentTick := GetTickCount;
  if (RookPreflightLastSweepTick <> 0) and ((CurrentTick - RookPreflightLastSweepTick) < 10000) then
    Exit;

  RookPreflightLastSweepTick := CurrentTick;
  ResultCode := 40;
  ResweepOk := RunRookPreflightHelper('close', '', ResultCode);
  if ResweepOk then
    Log('Rook process preflight re-sweep exit code: ' + IntToStr(ResultCode))
  else
    Log('Rook process preflight re-sweep failed to launch; assumed exit code: ' + IntToStr(ResultCode));

  if ((not ResweepOk) or (ResultCode <> 0)) then
  begin
    RookPreflightResweepEnabled := False;
    FailureMessage := RookPreflightFailureMessage(ResultCode);
    Log('Rook process preflight re-sweep failed: ' + FailureMessage);
  end;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  AppDir: String;
begin
  if CurUninstallStep = usUninstall then
  begin
    RunOwnedUninstallCleanup();
  end
  else if CurUninstallStep = usPostUninstall then
  begin
    AppDir := RemoveBackslashUnlessRoot(ExpandFileName(ExpandConstant('{app}')));
    SafeDeleteFile(AppDir + '\install-ownership.json');
    SafeDeleteFile(AppDir + '\python_path.txt');
    RemoveDir(AppDir);
  end;
end;
