FM_DIR ?= $(HOME)/Library/Application Support/Steam/steamapps/common/Football Manager 27
BEP    := $(FM_DIR)/FM27-BepInEx/BepInEx
PLUGIN := $(BEP)/plugins/ManMarking
DLL    := src/ManMarking/bin/Release/ManMarking.dll

.PHONY: help build release install uninstall log scan check clean cmd

help: ## Show targets
	@grep -E '^[a-z-]+:.*##' $(MAKEFILE_LIST) | awk -F':.*## ' '{printf "  %-13s %s\n", $$1, $$2}'

build: ## Build the plugin DLL
	dotnet build src/ManMarking -c Release

check: ## Verify BepInEx is installed and has started
	@test -d "$(BEP)" || { echo "BepInEx not found: $(BEP)"; exit 1; }
	@grep -q "Chainloader startup complete" "$(BEP)/LogOutput.log" \
		&& echo "OK: BepInEx chainloader started" \
		|| { echo "BepInEx installed but not started yet (no 'Chainloader startup complete')"; exit 1; }

install: build check ## Build and copy the plugin into FM27-BepInEx/BepInEx/plugins
	mkdir -p "$(PLUGIN)"
	cp $(DLL) "$(PLUGIN)/"
	@echo "Installed -> $(PLUGIN). Launch FM27 from Steam."

VERSION := $(shell sed -n 's:.*<Version>\(.*\)</Version>.*:\1:p' src/ManMarking/ManMarking.csproj)

release: build ## Build dist/ManMarking-<version>.zip (+ .sha256) for GitHub Releases
	rm -rf dist/stage && mkdir -p dist/stage/BepInEx/plugins/ManMarking
	cp $(DLL) dist/stage/BepInEx/plugins/ManMarking/
	cp README.md LICENSE CHANGELOG.md dist/stage/BepInEx/plugins/ManMarking/
	rm -f dist/ManMarking-$(VERSION).zip
	cd dist/stage && zip -qrX ../ManMarking-$(VERSION).zip BepInEx
	cd dist && shasum -a 256 ManMarking-$(VERSION).zip > ManMarking-$(VERSION).zip.sha256
	rm -rf dist/stage
	@unzip -l dist/ManMarking-$(VERSION).zip && cat dist/ManMarking-$(VERSION).zip.sha256

uninstall: ## Remove the plugin from BepInEx
	rm -rf "$(PLUGIN)"

log: ## Show this plugin's lines from the BepInEx log
	@grep -n "Man Marking\|ManMarking\|Interop scan" "$(BEP)/LogOutput.log" || echo "No plugin lines in log yet"

scan: ## Show the in-game scan result
	@cat "$(PLUGIN)/ManMarking-scan.txt"


cmd: ## Send a write-test command to the running plugin, e.g. make cmd C="ucd 4584934476054778770 i32 33"
	@test -n "$(C)" || (echo 'usage: make cmd C="ucd <key> <type> <value>"'; exit 2)
	@printf '%s\n' "$(C)" > "$(PLUGIN)/ManMarking-cmd.txt" && echo "queued: $(C)"

clean: ## Remove build output
	dotnet clean src/ManMarking -c Release
	rm -rf src/ManMarking/bin src/ManMarking/obj
