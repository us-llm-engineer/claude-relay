#!/bin/sh
# Builds ClaudeRelay.exe with the C# compiler that ships with Windows (no SDK needed). Run from WSL.
set -e
ROOT=$(cd "$(dirname "$0")" && pwd); W=$(wslpath -w "$ROOT")
CSC='C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe'; WPF='C:\Windows\Microsoft.NET\Framework64\v4.0.30319\WPF'
OUT=${1:-'C:\ClaudeRelay\ClaudeRelay.exe'}
cmd.exe /c "$CSC /nologo /target:winexe /out:$OUT /r:System.dll /r:System.Core.dll /r:System.Drawing.dll /r:System.Windows.Forms.dll /r:System.Web.Extensions.dll /r:$WPF\\UIAutomationClient.dll /r:$WPF\\UIAutomationTypes.dll /r:$WPF\\WindowsBase.dll /resource:$W\\relay\\relay.py,relay.py /resource:$W\\relay\\relayd.py,relayd.py /resource:$W\\relay\\watch.py,watch.py /resource:$W\\relay\\accounts.py,accounts.py /resource:$W\\relay\\usage.py,usage.py $W\\app\\Program.cs" 2>&1 | tr -d '\r' | grep -v "^CMD.EXE\|UNC paths\|current directory\|^'" || true
