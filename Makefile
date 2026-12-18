APP      := build/TabloTV.app
ARCHS    := --arch arm64 --arch x86_64
BINARY    = $(shell swift build -c release $(ARCHS) --show-bin-path)/TabloTV
# Optional: `make app VERSION=1.2.3` stamps the bundle's version (the release
# workflow passes the tag). Left empty, Info.plist's own version is used.
VERSION  ?=

.PHONY: app run clean

app:
	swift build -c release $(ARCHS)
	rm -rf $(APP)
	mkdir -p $(APP)/Contents/MacOS
	mkdir -p $(APP)/Contents/Resources
	cp Support/Info.plist $(APP)/Contents/Info.plist
	@if [ -n "$(VERSION)" ]; then \
		plutil -replace CFBundleShortVersionString -string "$(VERSION)" $(APP)/Contents/Info.plist && \
		plutil -replace CFBundleVersion -string "$(VERSION)" $(APP)/Contents/Info.plist; \
	fi
	cp Support/AppIcon.icns $(APP)/Contents/Resources/AppIcon.icns
	cp $(BINARY) $(APP)/Contents/MacOS/TabloTV
	codesign --force --sign - $(APP)
	@echo "Built $(APP)"

run: app
	open $(APP)

clean:
	rm -rf .build build
