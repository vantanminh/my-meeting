#!/usr/bin/env bash
set -euo pipefail

usage() {
    echo "Usage: $0 <publish-dir> <version> <output-dir>" >&2
}

publish_dir=${1:-}
version=${2:-}
output_dir=${3:-}

if [[ -z "$publish_dir" || -z "$version" || -z "$output_dir" ]]; then
    usage
    exit 1
fi

if [[ ! "$version" =~ ^[0-9]+\.[0-9]+\.[0-9]+$ ]]; then
    echo "Version must use MAJOR.MINOR.PATCH format. Received: $version" >&2
    exit 1
fi

if [[ ! -f "$publish_dir/MeetingAssistant.exe" ]]; then
    echo "MeetingAssistant.exe was not found in $publish_dir" >&2
    exit 1
fi

if ! command -v rpmbuild >/dev/null 2>&1; then
    echo "rpmbuild is required. On Fedora install it with: sudo dnf install rpm-build" >&2
    exit 1
fi

name=meeting-assistant
repo_root=$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)
work_dir=$(mktemp -d)
trap 'rm -rf "$work_dir"' EXIT

payload="$work_dir/$name-$version"
mkdir -p \
    "$payload/opt/$name" \
    "$payload/usr/bin" \
    "$payload/usr/share/applications" \
    "$payload/usr/share/icons/hicolor/scalable/apps" \
    "$output_dir"

cp -a "$publish_dir"/. "$payload/opt/$name/"
chmod 755 "$payload/opt/$name/MeetingAssistant.exe"
cp "$repo_root/installer/meeting-assistant.svg" "$payload/usr/share/icons/hicolor/scalable/apps/$name.svg"

cat > "$payload/usr/bin/$name" <<'LAUNCHER'
#!/bin/sh
export WINEDEBUG=-all
exec wine /opt/meeting-assistant/MeetingAssistant.exe "$@"
LAUNCHER
chmod 755 "$payload/usr/bin/$name"

cat > "$payload/usr/share/applications/$name.desktop" <<'DESKTOP'
[Desktop Entry]
Type=Application
Name=Meeting Assistant
Comment=Record meetings and review transcripts, summaries, decisions, and action items
Exec=meeting-assistant
Icon=meeting-assistant
Terminal=false
Categories=Office;AudioVideo;
StartupNotify=true
DESKTOP

topdir="$work_dir/rpmbuild"
mkdir -p "$topdir"/{BUILD,BUILDROOT,RPMS,SOURCES,SPECS,SRPMS}
tar -C "$work_dir" -czf "$topdir/SOURCES/$name-$version.tar.gz" "$name-$version"

cat > "$topdir/SPECS/$name.spec" <<SPEC
Name:           $name
Version:        $version
Release:        1%{?dist}
Summary:        Meeting Assistant desktop compatibility package
License:        Proprietary
Source0:        %{name}-%{version}.tar.gz
Requires:       wine
BuildArch:      x86_64
%define debug_package %{nil}

%description
Meeting Assistant packages the self-contained Windows desktop build with a
Fedora launcher that runs it through Wine. This compatibility package makes
the application installable on Fedora; Windows-specific audio integration can
differ from native Windows behavior.

%prep
%setup -q

%build

%install
rm -rf %{buildroot}
mkdir -p %{buildroot}
cp -a opt usr %{buildroot}/

%files
/opt/$name
/usr/bin/$name
/usr/share/applications/$name.desktop
/usr/share/icons/hicolor/scalable/apps/$name.svg

%changelog
* Sun Dec 13 2026 Meeting Assistant maintainers
- Automated Fedora compatibility package
SPEC

rpmbuild -bb --define "_topdir $topdir" "$topdir/SPECS/$name.spec" >/dev/null

rpm_count=0
while IFS= read -r -d '' rpm_file; do
    cp "$rpm_file" "$output_dir/"
    echo "Built $output_dir/$(basename "$rpm_file")"
    rpm_count=$((rpm_count + 1))
done < <(find "$topdir/RPMS" -type f -name '*.rpm' -print0)

if [[ "$rpm_count" -eq 0 ]]; then
    echo "rpmbuild completed but no RPM was produced" >&2
    exit 1
fi
