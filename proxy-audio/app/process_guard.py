"""Pilnowanie procesów potomnych modeli AI (whisper-cli / llama-server).

Wymóg: proces modelu ma być DZIECKIEM procesu usługi proxy i ginąć razem z nim —
także przy twardym, niekontrolowanym zamknięciu proxy (taskkill /F, crash, brak
szansy na sprzątanie w Pythonie).

- Windows: Job Object z flagą ``JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE``. Każdy proces
  modelu przypisujemy do joba. Gdy ostatni uchwyt joba zostaje zamknięty — a dzieje
  się to automatycznie, gdy proces proxy znika z JAKIEGOKOLWIEK powodu — system
  zabija wszystkie procesy w jobie. To daje gwarancję na poziomie OS, niezależną od
  tego, czy Python zdążył posprzątać.
- Linux: ``prctl(PR_SET_PDEATHSIG, SIGKILL)`` przez ``preexec_fn`` — dziecko dostaje
  SIGKILL, gdy zginie rodzic.
- Inne platformy: brak twardej gwarancji (pozostaje zwykły terminate przy zamknięciu).
"""

from __future__ import annotations

import ctypes
import signal
import sys

_IS_WINDOWS = sys.platform == "win32"
_IS_LINUX = sys.platform.startswith("linux")


class ProcessGuard:
    """Singleton trzymający job kill-on-close (Windows) lub preexec (Linux)."""

    def __init__(self) -> None:
        self._job = None
        self._k32 = None
        if _IS_WINDOWS:
            try:
                self._job = self._create_windows_job()
            except Exception:
                self._job = None

    # ----------------------------- Windows --------------------------------
    def _create_windows_job(self):
        import ctypes.wintypes as w

        k32 = ctypes.WinDLL("kernel32", use_last_error=True)

        k32.CreateJobObjectW.restype = w.HANDLE
        k32.CreateJobObjectW.argtypes = [ctypes.c_void_p, w.LPCWSTR]
        job = k32.CreateJobObjectW(None, None)
        if not job:
            return None

        class JOBOBJECT_BASIC_LIMIT_INFORMATION(ctypes.Structure):
            _fields_ = [
                ("PerProcessUserTimeLimit", w.LARGE_INTEGER),
                ("PerJobUserTimeLimit", w.LARGE_INTEGER),
                ("LimitFlags", w.DWORD),
                ("MinimumWorkingSetSize", ctypes.c_size_t),
                ("MaximumWorkingSetSize", ctypes.c_size_t),
                ("ActiveProcessLimit", w.DWORD),
                ("Affinity", ctypes.c_size_t),
                ("PriorityClass", w.DWORD),
                ("SchedulingClass", w.DWORD),
            ]

        class IO_COUNTERS(ctypes.Structure):
            _fields_ = [
                ("ReadOperationCount", ctypes.c_ulonglong),
                ("WriteOperationCount", ctypes.c_ulonglong),
                ("OtherOperationCount", ctypes.c_ulonglong),
                ("ReadTransferCount", ctypes.c_ulonglong),
                ("WriteTransferCount", ctypes.c_ulonglong),
                ("OtherTransferCount", ctypes.c_ulonglong),
            ]

        class JOBOBJECT_EXTENDED_LIMIT_INFORMATION(ctypes.Structure):
            _fields_ = [
                ("BasicLimitInformation", JOBOBJECT_BASIC_LIMIT_INFORMATION),
                ("IoInfo", IO_COUNTERS),
                ("ProcessMemoryLimit", ctypes.c_size_t),
                ("JobMemoryLimit", ctypes.c_size_t),
                ("PeakProcessMemoryUsed", ctypes.c_size_t),
                ("PeakJobMemoryUsed", ctypes.c_size_t),
            ]

        job_object_extended_limit_information = 9
        kill_on_job_close = 0x00002000

        info = JOBOBJECT_EXTENDED_LIMIT_INFORMATION()
        info.BasicLimitInformation.LimitFlags = kill_on_job_close

        k32.SetInformationJobObject.restype = w.BOOL
        k32.SetInformationJobObject.argtypes = [w.HANDLE, ctypes.c_int, ctypes.c_void_p, w.DWORD]
        ok = k32.SetInformationJobObject(
            job, job_object_extended_limit_information, ctypes.byref(info), ctypes.sizeof(info)
        )
        if not ok:
            k32.CloseHandle(job)
            return None

        self._k32 = k32
        return job

    # ------------------------------ API ------------------------------------
    @property
    def enabled(self) -> bool:
        """Czy twarda gwarancja ubijania dzieci jest aktywna na tej platformie."""
        if _IS_WINDOWS:
            return self._job is not None
        return _IS_LINUX

    def assign_pid(self, pid: int) -> bool:
        """Przypisuje działający proces (po PID) do joba kill-on-close (Windows)."""
        if not _IS_WINDOWS or not self._job or not pid:
            return False
        import ctypes.wintypes as w

        k32 = self._k32
        process_set_quota = 0x0100
        process_terminate = 0x0001

        k32.OpenProcess.restype = w.HANDLE
        k32.OpenProcess.argtypes = [w.DWORD, w.BOOL, w.DWORD]
        hproc = k32.OpenProcess(process_set_quota | process_terminate, False, pid)
        if not hproc:
            return False
        try:
            k32.AssignProcessToJobObject.restype = w.BOOL
            k32.AssignProcessToJobObject.argtypes = [w.HANDLE, w.HANDLE]
            return bool(k32.AssignProcessToJobObject(self._job, hproc))
        finally:
            k32.CloseHandle(hproc)

    def posix_preexec(self):
        """Callable do ``preexec_fn`` (Linux): PR_SET_PDEATHSIG=SIGKILL. Inaczej None."""
        if not _IS_LINUX:
            return None

        def _set_pdeathsig() -> None:  # pragma: no cover — wykonywane w procesie dziecka
            libc = ctypes.CDLL("libc.so.6", use_errno=True)
            pr_set_pdeathsig = 1
            libc.prctl(pr_set_pdeathsig, signal.SIGKILL)

        return _set_pdeathsig


# Jedna instancja na proces usługi — uchwyt joba żyje tak długo jak proces proxy.
guard = ProcessGuard()
