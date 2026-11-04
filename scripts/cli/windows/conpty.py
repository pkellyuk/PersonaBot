"""Owned Windows pseudoconsole transport for packaged CLI acceptance.

Uses the native ConPTY API, not Windows Terminal UI automation. API contract:
https://learn.microsoft.com/windows/console/creating-a-pseudoconsole-session
"""
import ctypes as c
from ctypes import wintypes as w
import os
import queue
import subprocess
import threading

assert os.name == 'nt', 'ConPTY requires Windows'
k = c.WinDLL('kernel32', use_last_error=True)
SIZE = c.c_size_t


class Coord(c.Structure):
    _fields_ = [('x', c.c_short), ('y', c.c_short)]


class Startup(c.Structure):
    _fields_ = [('cb', w.DWORD), ('reserved', w.LPWSTR), ('desktop', w.LPWSTR), ('title', w.LPWSTR),
               ('x', w.DWORD), ('y', w.DWORD), ('width', w.DWORD), ('height', w.DWORD),
               ('chars_x', w.DWORD), ('chars_y', w.DWORD), ('fill', w.DWORD), ('flags', w.DWORD),
               ('show', w.WORD), ('reserved_size', w.WORD), ('reserved_bytes', c.c_void_p),
               ('stdin', w.HANDLE), ('stdout', w.HANDLE), ('stderr', w.HANDLE)]


class StartupEx(c.Structure):
    _fields_ = [('startup', Startup), ('attributes', c.c_void_p)]


class ProcessInfo(c.Structure):
    _fields_ = [('process', w.HANDLE), ('thread', w.HANDLE), ('pid', w.DWORD), ('tid', w.DWORD)]


def api(name, result, *arguments):
    fn = getattr(k, name)
    fn.restype, fn.argtypes = result, list(arguments)
    return fn


create_pipe = api('CreatePipe', w.BOOL, c.POINTER(w.HANDLE), c.POINTER(w.HANDLE), c.c_void_p, w.DWORD)
create_pc = api('CreatePseudoConsole', c.c_long, Coord, w.HANDLE, w.HANDLE, w.DWORD, c.POINTER(w.HANDLE))
close_pc = api('ClosePseudoConsole', None, w.HANDLE)
resize_pc = api('ResizePseudoConsole', c.c_long, w.HANDLE, Coord)
close_handle = api('CloseHandle', w.BOOL, w.HANDLE)
initialize_attributes = api('InitializeProcThreadAttributeList', w.BOOL, c.c_void_p, w.DWORD, w.DWORD, c.POINTER(SIZE))
update_attribute = api('UpdateProcThreadAttribute', w.BOOL, c.c_void_p, w.DWORD, SIZE, c.c_void_p, SIZE, c.c_void_p, c.c_void_p)
delete_attributes = api('DeleteProcThreadAttributeList', None, c.c_void_p)
create_process = api('CreateProcessW', w.BOOL, w.LPCWSTR, w.LPWSTR, c.c_void_p, c.c_void_p, w.BOOL,
                     w.DWORD, c.c_void_p, w.LPCWSTR, c.POINTER(StartupEx), c.POINTER(ProcessInfo))
read_file = api('ReadFile', w.BOOL, w.HANDLE, c.c_void_p, w.DWORD, c.POINTER(w.DWORD), c.c_void_p)
write_file = api('WriteFile', w.BOOL, w.HANDLE, c.c_void_p, w.DWORD, c.POINTER(w.DWORD), c.c_void_p)
get_exit = api('GetExitCodeProcess', w.BOOL, w.HANDLE, c.POINTER(w.DWORD))
terminate = api('TerminateProcess', w.BOOL, w.HANDLE, w.UINT)
wait = api('WaitForSingleObject', w.DWORD, w.HANDLE, w.DWORD)


def checked(ok):
    if not ok:
        raise c.WinError(c.get_last_error())


class ConPty:
    def __init__(self, command, cwd, env, columns=120, rows=36):
        self.pc = w.HANDLE()
        self.process = None
        self.input = w.HANDLE()
        self.output = w.HANDLE()
        self.reader = self.writer = None
        self.output_queue = queue.Queue()
        self.input_queue = queue.Queue()
        self.error = None
        self.bytes_read = 0
        self.closed = False
        child_input, child_output = w.HANDLE(), w.HANDLE()
        attributes = None
        attributes_initialized = False
        try:
            checked(create_pipe(c.byref(child_input), c.byref(self.input), None, 0))
            checked(create_pipe(c.byref(self.output), c.byref(child_output), None, 0))
            hr = create_pc(Coord(columns, rows), child_input, child_output, 0, c.byref(self.pc))
            if hr < 0:
                raise OSError(f'CreatePseudoConsole failed: {hr:#x}')
            self.reader = threading.Thread(target=self._read, daemon=True)
            self.writer = threading.Thread(target=self._write, daemon=True)
            self.reader.start()
            self.writer.start()
            size = SIZE()
            initialize_attributes(None, 1, 0, c.byref(size))
            attributes = c.create_string_buffer(size.value)
            checked(initialize_attributes(attributes, 1, 0, c.byref(size)))
            attributes_initialized = True
            checked(update_attribute(attributes, 0, 0x20016, self.pc, c.sizeof(self.pc), None, None))
            startup = StartupEx()
            startup.startup.cb = c.sizeof(StartupEx)
            # Prevent redirected handles in this test runner being copied into
            # the child instead of its ConPTY console handles. Null handles are
            # supplied deliberately; Windows connects them to the pseudoconsole.
            # https://github.com/microsoft/terminal/discussions/15814
            startup.startup.flags = 0x100  # STARTF_USESTDHANDLES
            startup.attributes = c.cast(attributes, c.c_void_p)
            info = ProcessInfo()
            environment = c.create_unicode_buffer('\0'.join(f'{name}={value}' for name, value in sorted(env.items(), key=lambda item: item[0].upper())) + '\0\0')
            command_line = c.create_unicode_buffer(subprocess.list2cmdline(command))
            checked(create_process(command[0], command_line, None, None, False, 0x80000 | 0x400,
                                   environment, str(cwd), c.byref(startup), c.byref(info)))
            self.process, self.pid = info.process, info.pid
            close_handle(info.thread)
        except BaseException:
            for handle in (child_input, child_output):
                if handle:
                    close_handle(handle)
                    handle.value = None
            self.close()
            raise
        finally:
            if attributes_initialized:
                delete_attributes(attributes)
            for handle in (child_input, child_output):
                if handle:
                    close_handle(handle)

    def _read(self):
        data, count = c.create_string_buffer(65536), w.DWORD()
        while read_file(self.output, data, len(data), c.byref(count), None):
            if not count.value:
                break
            self.bytes_read += count.value
            if self.bytes_read > 32 * 1024 * 1024:
                self.error = RuntimeError('ConPTY output exceeded 32 MiB')
            else:
                self.output_queue.put(data.raw[:count.value])
        self.output_queue.put(None)

    def _write(self):
        while True:
            entry = self.input_queue.get()
            if entry is None:
                return
            data, done, result = entry
            try:
                while data:
                    count = w.DWORD()
                    checked(write_file(self.input, data, len(data), c.byref(count), None))
                    if not count.value:
                        raise OSError('ConPTY input made no progress')
                    data = data[count.value:]
            except BaseException as error:
                result.append(error)
            finally:
                done.set()

    def send(self, data):
        done, result = threading.Event(), []
        self.input_queue.put((data, done, result))
        if not done.wait(5):
            raise TimeoutError('ConPTY input writer timed out')
        if result:
            raise result[0]

    def poll(self):
        if not self.process:
            return None
        code = w.DWORD()
        checked(get_exit(self.process, c.byref(code)))
        return None if code.value == 259 else code.value

    def resize(self, columns, rows):
        hr = resize_pc(self.pc, Coord(columns, rows))
        if hr < 0:
            raise OSError(f'ResizePseudoConsole failed: {hr:#x}')

    def close(self):
        if self.closed:
            return
        self.closed = True
        try:
            if self.process and self.poll() is None:
                checked(terminate(self.process, 137))
                if wait(self.process, 5000) != 0:
                    raise TimeoutError('Owned ConPTY child did not exit')
        finally:
            self.input_queue.put(None)
            if self.writer:
                self.writer.join(5)
            if self.pc:
                closing = threading.Thread(target=close_pc, args=(self.pc,), daemon=True)
                closing.start()
                closing.join(10)
                if closing.is_alive():
                    raise TimeoutError('ConPTY teardown did not drain')
            if self.reader:
                self.reader.join(5)
            for handle in (self.input, self.output, self.process):
                if handle:
                    close_handle(handle)
            if (self.reader and self.reader.is_alive()) or (self.writer and self.writer.is_alive()):
                raise RuntimeError('ConPTY I/O thread survived cleanup')
