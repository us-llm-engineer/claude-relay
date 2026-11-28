# Claude Relay CI/CD (fail-fast): cheap and certain first, fail fast. `make ci` = doctor, static, build, test, smoke. `make ship` = the deploy; it runs no tests.
# The pipeline (scripts/cd/pipeline.sh, started by systemd relay-cd.path on a commit to main) runs exactly these targets; nothing else defines a stage.
# Local, not the cicd runner: the build needs Windows csc.exe and the swap restarts the Windows app.
SHELL := /bin/bash
export PATH := /usr/local/bin:/usr/bin:/bin:/mnt/c/WINDOWS/system32:/mnt/c/WINDOWS:/mnt/c/WINDOWS/System32/WindowsPowerShell/v1.0:$(PATH)
SHA   := $(shell git rev-parse --short HEAD)
EXE   := /mnt/c/ClaudeRelay/build/ClaudeRelay-$(SHA).exe
WINEXE := C:\ClaudeRelay\build\ClaudeRelay-$(SHA).exe
STAGE := scripts/cd/stage.sh
TESTS := relay/test_billing.py relay/test_ctrlb.py relay/test_resume.py
FLOOR := 20

.PHONY: ci doctor static build test smoke ship
ci: doctor static build test smoke

doctor:
	@$(STAGE) doctor scripts/cd/doctor.sh
static:
	@$(STAGE) static scripts/cd/static.sh
build:
	@$(STAGE) build env EXE=$(EXE) WINEXE='$(WINEXE)' scripts/cd/build.sh
test:
	@$(STAGE) test env FLOOR=$(FLOOR) TESTS='$(TESTS)' scripts/cd/test.sh
smoke:
	@$(STAGE) smoke env EXE=$(EXE) scripts/cd/smoke.sh
ship:
	@$(STAGE) ship env EXE=$(EXE) scripts/cd/ship.sh
