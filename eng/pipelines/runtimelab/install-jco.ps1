$RootPath = $Args[0]

$NpmExePath = $Env:NPM_EXECUTABLE

Set-Location -Path $RootPath

# NAOT-LLVM: the version of the SharedLibrary test, which its driver was written for. Newer versions depend on
# oxc-minify, whose native binding npm fails to install on some hosts (https://github.com/npm/cli/issues/4828).
& $NpmExePath install @bytecodealliance/jco@1.3.1
& $NpmExePath install @bytecodealliance/preview2-shim

