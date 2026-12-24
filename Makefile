# Lyn F#. `make` is all that a newcomer needs: the .NET SDK 11.0, which has F#'s compiler in it.
SOURCES := $(shell find server src -name '*.cs' -o -name '*.fs' -o -name '*.fsproj' -o -name '*.csproj' -o -name '*.lynfs' -o -name '*.json' -o -name '*.js' -o -name '*.css' -o -name '*.svg' | grep -v /obj/) $(wildcard runtime/dist/*)

# One suite: make test-core. They need Node and jsdom: npm ci
SUITES := core same secrets language cli demos studio lessons lsp docs

.PHONY: all test clean runtime $(SUITES:%=test-%)
all: build/lynfs/.done

build/lynfs/.done: $(SOURCES) Directory.Build.props
	dotnet build src/lynfs/lynfs.fsproj -c Release -m:2 -nodeReuse:false -nologo -clp:ErrorsOnly -o build/lynfs
	touch $@

test: all
	$(MAKE) -j2 $(SUITES:%=test-%)

$(SUITES:%=test-%): test-%: build/lynfs/.done
	node tests/$*.mjs

# After a change in runtime/*.js: the files that pages load
runtime:
	node runtime/build.mjs

clean:
	rm -rf build
