# Native x86 operating-system targets (#609)

## Requirements (MoSCoW)

- Must: select FreeBSD independently of x86 word width with `--platform freebsd-x86-32` or `--platform freebsd-x64`. Existing platform names keep their Linux behavior.
- Must: produce a static, FreeBSD-branded ELF executable without a host assembler, linker or C library. PRINT, integer/float computations and END reuse the existing native compiler and portable runtime.
- Must: emit the FreeBSD system-call ABI for read, write and exit; translate carry/positive errno to the portable runtime's negative-error convention. Preserve process argument/environment addressing.
- Must: reject other OS-dependent primitives explicitly until ported, rather than emit Linux calls for a FreeBSD executable. OS-independent runtime intrinsics remain available.
- Should: retain ELF relocatable objects and archives with the selected ABI.
- Could: port additional file, terminal, clock and directory operations and other OSes.
- Won't: introduce a separate BASIC compiler, external dependencies or Linux emulation.

## Observable behavior

- Given a BASIC program printing text and terminating, when compiled for either FreeBSD width, then its ELF class/machine and OSABI identify the requested target and it prints the expected text and exits successfully on the matching FreeBSD kernel.
- Given an explicitly requested exit status, when the program exits, then the kernel receives that status.
- Given the existing Linux platforms, when compiled, then their ELF branding and existing calling conventions remain unchanged.
- Given an unsupported FreeBSD system primitive, when required by the final IR, then compilation fails with a named diagnostic and no output executable.

## ABI specification

FreeBSD ELF uses EI_OSABI 9. Native syscall numbers for exit, read and write are 1, 3 and 4. On i386 the arguments are stack words following a return-address-sized slot at ESP, with the number in EAX and INT 80h. Restore ESP after returning. On amd64 the first three arguments are RDI, RSI and RDX, with the number in EAX and SYSCALL. Carry indicates an error; negate the returned errno before passing it to the portable runtime. At amd64 entry RDI points to the original argument vector (argc followed by argv); i386 uses ESP. No Linux-specific calls may leak into the FreeBSD image.

References (ABI facts only, independent implementation):
- [FreeBSD x86 assembly documentation](https://docs.freebsd.org/en/articles/x86-assembly/)
- [FreeBSD ELF loader](https://cgit.freebsd.org/src/tree/sys/kern/imgact_elf.c)
- [FreeBSD ELF constants](https://cgit.freebsd.org/src/tree/sys/sys/elf_common.h)
- [FreeBSD amd64 process entry](https://cgit.freebsd.org/src/tree/sys/amd64/amd64/exec_machdep.c)
- [FreeBSD system call conventions](https://john-millikin.com/unix-syscalls)

The FreeBSD kernel sources are BSD-licensed; only ABI facts are used, not implementation code. The existing managed ELF writer and assembler remain the implementation.
