; 트레이 상주형 "클릭 후 캡처" 반복 프로그램 (AutoHotkey v2)
; 실행 인수 /start : 실행하자마자 시작 창을 연다
#Requires AutoHotkey v2.0
#SingleInstance Ignore
Persistent

global REG_KEY := "HKCU\Software\ClickCapture"
global MIN_SEC := 0.5, MAX_SEC := 3600
global BaseDir := PicturesDir() "\ClickCapture"
global LastDir := ""
global Dlg := 0                 ; 시작 다이얼로그 (없으면 0)
global Running := false, StopFlag := false
global LastCount := 10, LastFirst := false
global LastSec := LoadInterval()
global IsStartingUp := false

SetPerMonitorDpi()
DetectHiddenWindows false
SetWinDelay -1

; GDI+ 초기화
DllCall("LoadLibrary", "Str", "gdiplus")
global GdipToken := 0
si := Buffer(A_PtrSize = 8 ? 24 : 16, 0)
NumPut("UInt", 1, si)
DllCall("gdiplus\GdiplusStartup", "Ptr*", &GdipToken, "Ptr", si, "Ptr", 0)
OnExit(ShutdownGdip)

global IdleIcon := MakeIcon(0xFF286EDC), RunIcon := MakeIcon(0xFFDC3232)
SetupTray()
if A_Args.Length && A_Args[1] = "/start"
    OpenDialog()

; ───────────────────────── 트레이 ─────────────────────────

SetupTray() {
    A_IconTip := "클릭 캡처"
    TraySetIcon("HICON:*" IdleIcon)
    m := A_TrayMenu
    m.Delete()
    m.Add("시작(&S)...", (*) => OpenDialog())
    m.Add("중지(&T)`tEsc", (*) => StopRun())
    m.Add()
    m.Add("저장 폴더 열기(&O)", (*) => OpenFolder())
    m.Add()
    m.Add("종료(&X)", (*) => ExitApp())
    m.Default := "시작(&S)..."     ; 더블클릭 = 시작
    m.Disable("중지(&T)`tEsc")
}

OpenFolder() {
    dir := LastDir != "" ? LastDir : BaseDir
    DirCreate(dir)
    Run('explorer.exe "' dir '"')
}

StopRun(*) {
    global StopFlag := true
}

LoadInterval() {
    ms := RegRead(REG_KEY, "IntervalMs", 2000)      ; 기본 2초
    if !IsInteger(ms)
        ms := 2000
    return Max(MIN_SEC, Min(MAX_SEC, ms / 1000))
}

; ─────────────────────── 시작 다이얼로그 ───────────────────────

OpenDialog() {
    global Dlg
    if Running
        return
    if Dlg {
        Dlg.Show()
        return
    }
    g := Gui("+AlwaysOnTop -MinimizeBox -MaximizeBox", "클릭 캡처 시작")
    g.SetFont("s9", "맑은 고딕")
    g.AddText("x16 y19 w80", "반복 횟수:")
    g.AddEdit("x100 y16 w100 vCount Number")
    g.AddUpDown("Range1-99999 0x80", LastCount)      ; 0x80 = 천 단위 쉼표 없음
    g.AddText("x16 y53 w80", "주기(초):")
    g.AddEdit("x100 y50 w82 vSec", Format("{:.1f}", LastSec))
    ; 주기는 소수라서 위/아래 버튼 동작을 직접 처리 (0.5초 단위)
    spin := g.AddUpDown("x182 y50 w18 h24 -16 -2 Range-1-1", 0)
    spin.OnEvent("Change", SpinSec)
    g.AddCheckbox("x18 y86 vFirst" (LastFirst ? " Checked" : ""), "첫 클릭 전 현재 화면도 캡처 (+1장)")
    g.AddText("x16 y116 w310 h44 c0050B4 vStatus"
        , "대상 창에서 클릭할 위치를 Alt + 클릭하세요.`n바로 시작됩니다. (실행 중 Esc = 중지)")
    g.AddButton("x240 y170 w85 h28", "취소").OnEvent("Click", (*) => CloseDialog())
    g.OnEvent("Close", (*) => CloseDialog())
    g.OnEvent("Escape", (*) => CloseDialog())
    g.Show("w340 h212")
    Dlg := g
    g["Count"].Focus()
    SendMessage(0xB1, 0, -1, g["Count"])             ; EM_SETSEL: 전체 선택

    SpinSec(ctrl, *) {
        delta := ctrl.Value
        ctrl.Value := 0
        if !delta
            return
        v := IsNumber(g["Sec"].Value) ? Number(g["Sec"].Value) : 2.0
        g["Sec"].Value := Format("{:.1f}", Max(MIN_SEC, Min(MAX_SEC, v + delta * 0.5)))
    }
}

CloseDialog() {
    global Dlg
    if Dlg {
        g := Dlg
        Dlg := 0
        g.Destroy()
    }
}

DialogError(msg) {
    if !Dlg
        return
    Dlg["Status"].Opt("cFF0000")
    Dlg["Status"].Value := msg
    SoundPlay("*48")
}

; 다이얼로그가 열려 있고 커서가 다이얼로그 밖에 있을 때만 Alt+클릭을 가로챈다
CanPick() {
    if !Dlg || Running || IsStartingUp
        return false
    MouseGetPos(, , &win)
    return win != Dlg.Hwnd
}

#HotIf CanPick()
!LButton:: PickTarget()
#HotIf

PickTarget() {
    global LastCount, LastSec, LastFirst, IsStartingUp
    SetPerMonitorDpi()
    pt := CursorPos()
    Send("{Blind}{vkE8}")          ; Alt를 떼는 순간 메뉴가 활성화되지 않도록 더미 키

    if !Dlg
        return
    cnt := Dlg["Count"].Value, sec := Trim(Dlg["Sec"].Value)
    if !IsInteger(cnt) || cnt < 1 || cnt > 99999
        return DialogError("반복 횟수는 1 ~ 99999 사이로 입력하세요.")
    if !IsNumber(sec) || sec < MIN_SEC || sec > MAX_SEC
        return DialogError("주기는 0.5 ~ 3600초 사이로 입력하세요.")
    try {
        t := Target(pt.x, pt.y)
        blocked := t.IsProtected()
    } catch
        return DialogError("창을 찾지 못했습니다.`n다른 위치를 Alt + 클릭하세요.")
    if blocked
        return DialogError("캡처가 차단된 창이라 시작하지 않습니다.`n다른 창을 Alt + 클릭하거나 취소하세요.")

    LastCount := Integer(cnt)
    LastSec := Number(sec)
    LastFirst := !!Dlg["First"].Value
    try RegWrite(Round(LastSec * 1000), "REG_DWORD", REG_KEY, "IntervalMs")
    IsStartingUp := true
    CloseDialog()
    KeyWait("LButton")
    KeyWait("Alt")
    SetTimer(RunLoop.Bind(t, LastCount, Round(LastSec * 1000), LastFirst), -1)
}

; ───────────────────────── 반복 실행 ─────────────────────────

RunLoop(t, count, intervalMs, captureFirst) {
    global Running, StopFlag, LastDir, IsStartingUp
    Running := true, StopFlag := false, IsStartingUp := false
    A_TrayMenu.Disable("시작(&S)...")
    A_TrayMenu.Enable("중지(&T)`tEsc")
    TraySetIcon("HICON:*" RunIcon)
    Hotkey("Esc", StopRun, "On")

    saved := 0, err := "", cancelled := false
    try {
        LastDir := BaseDir "\" FormatTime(, "yyyyMMdd_HHmmss")
        DirCreate(LastDir)
        Wait(300)                  ; 다이얼로그가 화면에서 사라질 시간
        if captureFirst {
            EnsureFront(t)
            t.Capture(LastDir "\0000.png")
            saved++
        }
        start := A_TickCount, next := 0
        Loop count {
            A_IconTip := "클릭 캡처 - " A_Index " / " count
            ClickTarget(t)
            ; 클릭→캡처 한 바퀴를 설정한 주기에 맞춘다. 밀렸더라도 화면이 바뀔 시간은 확보한다.
            now := A_TickCount - start
            next := Max(next + intervalMs, now + intervalMs * 7 // 10)
            Wait(next - now)
            EnsureFront(t)
            t.Capture(LastDir "\" Format("{:04}", A_Index) ".png")
            saved++
        }
    } catch StopSignal
        cancelled := true
    catch as e
        err := e.Message

    Hotkey("Esc", "Off")
    Running := false
    A_TrayMenu.Enable("시작(&S)...")
    A_TrayMenu.Disable("중지(&T)`tEsc")
    TraySetIcon("HICON:*" IdleIcon)
    A_IconTip := "클릭 캡처"
    head := err != "" ? "오류로 중단: " err : cancelled ? "중지했습니다." : "완료했습니다."
    TrayTip(head "`n" saved "장 저장", "클릭 캡처", err != "" ? 3 : 1)
}

class StopSignal extends Error {
}

; 중지 요청을 바로 처리할 수 있는 대기
Wait(ms) {
    end := A_TickCount + ms
    Loop {
        if StopFlag
            throw StopSignal("stop")
        left := end - A_TickCount
        if left <= 0
            return
        Sleep(Min(left, 20))
    }
}

; 대상 창이 가려졌거나 최소화됐으면 앞으로 가져온다. 실패하면 엉뚱한 창을 누르지 않도록 중단.
EnsureFront(t) {
    SetPerMonitorDpi()
    t.CheckAlive()
    if DllCall("IsIconic", "Ptr", t.Root) {
        DllCall("ShowWindow", "Ptr", t.Root, "Int", 9)
        Wait(400)
    }
    fg := DllCall("GetForegroundWindow", "Ptr")
    if fg != t.Root && !(PidOf(fg) = t.Pid && RootOwner(fg) = RootOwner(t.Root)) {
        try WinActivate(t.Root)
        Wait(150)
    }
    if t.IsProtected()
        throw Error("캡처가 차단된 창입니다.")
    pt := t.ClickPoint()
    if !t.OwnsPoint(pt.x, pt.y)
        throw Error("클릭 위치가 다른 창에 가려져 있거나 대상 창 밖입니다.")
}

ClickTarget(t) {
    EnsureFront(t)
    pt := t.ClickPoint()
    old := CursorPos()
    swapped := DllCall("GetSystemMetrics", "Int", 23)
    SetCursor(pt.x, pt.y)
    Wait(30)
    SetCursor(pt.x, pt.y)          ; 대기 중 마우스가 움직였을 수 있으므로 누르기 직전에 다시 맞춤
    DllCall("mouse_event", "UInt", swapped ? 0x8 : 0x2, "Int", 0, "Int", 0, "UInt", 0, "UPtr", 0)
    Sleep(40)                      ; 누른 상태로 끝나지 않도록 중지 검사 없이 대기
    SetCursor(pt.x, pt.y)
    DllCall("mouse_event", "UInt", swapped ? 0x10 : 0x4, "Int", 0, "Int", 0, "UInt", 0, "UPtr", 0)
    Sleep(60)
    ; 사용자가 그사이 마우스를 움직이지 않았으면 원위치 (호버 효과가 찍히지 않도록)
    cur := CursorPos()
    if cur.x = pt.x && cur.y = pt.y
        SetCursor(old.x, old.y)
}

; ───────────────────────── 캡처 대상 ─────────────────────────

; 클릭 위치를 본문 왼쪽 위 기준으로 기억하므로 창이 움직여도 따라간다
class Target {
    __New(x, y) {
        this.Root := RootAt(x, y)
        if !this.Root
            throw Error("창 없음")
        this.Pid := PidOf(this.Root)
        this.Body := this.FindBody(x, y)
        r := ClientRect(this.Body)
        if !r
            throw Error("본문 없음")
        this.OffX := x - r.x, this.OffY := y - r.y
    }

    ; 브라우저/Electron/UWP는 탭·주소창까지 클라이언트 영역이므로, 실제 내용을 그리는 자식 창을 찾는다.
    FindBody(x, y) {
        best := 0, bestHit := false, bestArea := 0
        list := []
        try list := WinGetControlsHwnd(this.Root)
        for h in list {
            cls := ""
            try cls := WinGetClass(h)
            if cls != "Chrome_RenderWidgetHostHWND" && cls != "Windows.UI.Core.CoreWindow"
                continue
            if !DllCall("IsWindowVisible", "Ptr", h) || !(r := ClientRect(h))
                continue
            hit := x >= r.x && x < r.x + r.w && y >= r.y && y < r.y + r.h
            area := r.w * r.h
            ; 클릭 위치를 포함하는 것 우선, 그다음 큰 것
            if (hit && !bestHit) || (hit = bestHit && area > bestArea)
                best := h, bestHit := hit, bestArea := area
        }
        return best ? best : this.Root
    }

    CheckAlive() {
        if !DllCall("IsWindow", "Ptr", this.Root)
            throw Error("대상 창이 닫혔습니다.")
    }

    ; 본문의 현재 화면 좌표. 브라우저가 내용 창을 새로 만들었으면 다시 찾는다.
    BodyRect() {
        this.CheckAlive()
        r := ClientRect(this.Body)
        if r && (this.Body = this.Root || DllCall("IsWindowVisible", "Ptr", this.Body))
            return r
        if rr := ClientRect(this.Root) {
            this.Body := this.FindBody(rr.x + rr.w // 2, rr.y + rr.h // 2)
            if r := ClientRect(this.Body)
                return r
        }
        throw Error("대상 창의 본문 영역을 찾을 수 없습니다.")
    }

    ClickPoint() {
        r := this.BodyRect()
        return { x: r.x + this.OffX, y: r.y + this.OffY }
    }

    ; 그 화면 위치에 실제로 대상 창(또는 같은 프로그램의 팝업)이 있는지
    OwnsPoint(x, y) {
        h := RootAt(x, y)
        return h && (h = this.Root || PidOf(h) = this.Pid)
    }

    ; 대상 창, 또는 본문과 겹치는 같은 프로그램의 창에 캡처 차단이 걸려 있는지
    IsProtected() {
        if Affinity(this.Root)
            return true
        b := this.BodyRect()
        for h in WinGetList("ahk_pid " this.Pid) {
            if !Affinity(h) || DllCall("IsIconic", "Ptr", h) || !(r := ClientRect(h))
                continue
            if r.x < b.x + b.w && b.x < r.x + r.w && r.y < b.y + b.h && b.y < r.y + r.h
                return true
        }
        return false
    }

    Capture(file) {
        r := this.BodyRect()
        hdc := DllCall("GetDC", "Ptr", 0, "Ptr")
        mdc := DllCall("CreateCompatibleDC", "Ptr", hdc, "Ptr")
        bmp := DllCall("CreateCompatibleBitmap", "Ptr", hdc, "Int", r.w, "Int", r.h, "Ptr")
        old := DllCall("SelectObject", "Ptr", mdc, "Ptr", bmp, "Ptr")
        ok := DllCall("BitBlt", "Ptr", mdc, "Int", 0, "Int", 0, "Int", r.w, "Int", r.h
            , "Ptr", hdc, "Int", r.x, "Int", r.y, "UInt", 0x00CC0020)
        DllCall("SelectObject", "Ptr", mdc, "Ptr", old)
        img := 0, st := 1
        if ok && !DllCall("gdiplus\GdipCreateBitmapFromHBITMAP", "Ptr", bmp, "Ptr", 0, "Ptr*", &img) {
            clsid := Buffer(16)    ; PNG 인코더
            DllCall("ole32\CLSIDFromString", "Str", "{557CF406-1A04-11D3-9A73-0000F81EF32E}", "Ptr", clsid)
            st := DllCall("gdiplus\GdipSaveImageToFile", "Ptr", img, "WStr", file, "Ptr", clsid, "Ptr", 0)
            DllCall("gdiplus\GdipDisposeImage", "Ptr", img)
        }
        DllCall("DeleteObject", "Ptr", bmp)
        DllCall("DeleteDC", "Ptr", mdc)
        DllCall("ReleaseDC", "Ptr", 0, "Ptr", hdc)
        if st
            throw Error("이미지를 저장하지 못했습니다.")
    }
}

; ───────────────────────── Win32 도우미 ─────────────────────────

ShutdownGdip(*) {
    DllCall("gdiplus\GdiplusShutdown", "Ptr", GdipToken)
    return 0                       ; 0이 아니면 종료가 취소된다
}

SetPerMonitorDpi() {
    try DllCall("SetThreadDpiAwarenessContext", "Ptr", -3, "Ptr")
}

PicturesDir() {
    buf := Buffer(520, 0)
    DllCall("shell32\SHGetFolderPathW", "Ptr", 0, "Int", 0x27, "Ptr", 0, "UInt", 0, "Ptr", buf)
    return StrGet(buf, "UTF-16")
}

CursorPos() {
    p := Buffer(8, 0)
    DllCall("GetCursorPos", "Ptr", p)
    return { x: NumGet(p, 0, "Int"), y: NumGet(p, 4, "Int") }
}

SetCursor(x, y) => DllCall("SetCursorPos", "Int", x, "Int", y)

RootAt(x, y) {
    h := DllCall("WindowFromPoint", "Int64", (y << 32) | (x & 0xFFFFFFFF), "Ptr")
    return h ? DllCall("GetAncestor", "Ptr", h, "UInt", 2, "Ptr") : 0
}

RootOwner(h) => DllCall("GetAncestor", "Ptr", h, "UInt", 3, "Ptr")

PidOf(h) {
    pid := 0
    DllCall("GetWindowThreadProcessId", "Ptr", h, "UInt*", &pid)
    return pid
}

Affinity(h) {
    a := 0
    return DllCall("GetWindowDisplayAffinity", "Ptr", h, "UInt*", &a) ? a : 0
}

ClientRect(h) {
    rc := Buffer(16, 0), p := Buffer(8, 0)
    if !DllCall("GetClientRect", "Ptr", h, "Ptr", rc) || !DllCall("ClientToScreen", "Ptr", h, "Ptr", p)
        return 0
    w := NumGet(rc, 8, "Int"), ht := NumGet(rc, 12, "Int")
    if w <= 0 || ht <= 0
        return 0
    return { x: NumGet(p, 0, "Int"), y: NumGet(p, 4, "Int"), w: w, h: ht }
}

; 카메라 모양 트레이 아이콘을 그려서 HICON으로 반환
MakeIcon(argb) {
    bmp := 0, g := 0, b := 0, w := 0, icon := 0
    DllCall("gdiplus\GdipCreateBitmapFromScan0", "Int", 32, "Int", 32, "Int", 0, "Int", 0x26200A, "Ptr", 0, "Ptr*", &bmp)
    DllCall("gdiplus\GdipGetImageGraphicsContext", "Ptr", bmp, "Ptr*", &g)
    DllCall("gdiplus\GdipSetSmoothingMode", "Ptr", g, "Int", 4)
    DllCall("gdiplus\GdipCreateSolidFill", "UInt", argb, "Ptr*", &b)
    DllCall("gdiplus\GdipCreateSolidFill", "UInt", 0xFFFFFFFF, "Ptr*", &w)
    DllCall("gdiplus\GdipFillRectangleI", "Ptr", g, "Ptr", b, "Int", 10, "Int", 4, "Int", 12, "Int", 6)
    DllCall("gdiplus\GdipFillRectangleI", "Ptr", g, "Ptr", b, "Int", 1, "Int", 8, "Int", 30, "Int", 20)
    DllCall("gdiplus\GdipFillEllipseI", "Ptr", g, "Ptr", w, "Int", 8, "Int", 10, "Int", 16, "Int", 16)
    DllCall("gdiplus\GdipFillEllipseI", "Ptr", g, "Ptr", b, "Int", 12, "Int", 14, "Int", 8, "Int", 8)
    DllCall("gdiplus\GdipCreateHICONFromBitmap", "Ptr", bmp, "Ptr*", &icon)
    DllCall("gdiplus\GdipDeleteBrush", "Ptr", b)
    DllCall("gdiplus\GdipDeleteBrush", "Ptr", w)
    DllCall("gdiplus\GdipDeleteGraphics", "Ptr", g)
    DllCall("gdiplus\GdipDisposeImage", "Ptr", bmp)
    return icon
}
