# The files that NuGet expects in a package, for create-sdk-packages.ps1 and create-toolchain-package.ps1.
$RepositoryUrl = "https://github.com/GerardSmit/runtimelab"
$Notice = "This is not an official Microsoft package."

# nuget.org refuses a package with a license expression but without this URL for it, which "dotnet pack" adds itself.
function Get-LicenseUrl([string]$License)
{
    return "https://licenses.nuget.org/$($License.Replace(' ', '%20'))"
}

function Add-Entry([IO.Compression.ZipArchive]$Archive, [string]$Name, [string]$Text)
{
    $Writer = [IO.StreamWriter]::new($Archive.CreateEntry($Name).Open(), [Text.UTF8Encoding]::new($false))
    try { $Writer.Write($Text) } finally { $Writer.Dispose() }
}

# Adds the two files that NuGet writes for each package, and the nuspec with the metadata "$Extra".
function Add-PackageMetadata([IO.Compression.ZipArchive]$Archive, [string]$Id, [string]$Version, [string]$Commit, [string]$Description, [string]$Extra, [string[]]$Extensions, [string]$License = "MIT", [string[]]$FilesWithoutExtension = @())
{
    $Types = ($Extensions | Where-Object { $_ } | ForEach-Object { "  <Default Extension=`"$_`" ContentType=`"application/octet`" />" }) -join "`n"
    # A file without an extension, such as a header of libc++, is named itself.
    $Overrides = ($FilesWithoutExtension | Where-Object { $_ } | ForEach-Object { "  <Override PartName=`"/$([Security.SecurityElement]::Escape($_))`" ContentType=`"application/octet`" />" }) -join "`n"
    Add-Entry $Archive "[Content_Types].xml" @"
<?xml version="1.0" encoding="utf-8"?>
<Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types">
  <Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml" />
  <Default Extension="nuspec" ContentType="application/octet" />
$Types
$Overrides
</Types>
"@
    Add-Entry $Archive "_rels/.rels" @"
<?xml version="1.0" encoding="utf-8"?>
<Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">
  <Relationship Type="http://schemas.microsoft.com/packaging/2010/07/manifest" Target="/$Id.nuspec" Id="R1" />
</Relationships>
"@
    Add-Entry $Archive "$Id.nuspec" @"
<?xml version="1.0" encoding="utf-8"?>
<package xmlns="http://schemas.microsoft.com/packaging/2013/05/nuspec.xsd">
  <metadata>
    <id>$Id</id>
    <version>$Version</version>
    <authors>Gerard Smit</authors>
    <license type="expression">$License</license>
    <licenseUrl>$(Get-LicenseUrl $License)</licenseUrl>
    <projectUrl>$RepositoryUrl</projectUrl>
    <description>$Description $Notice</description>
    $Extra
    <repository type="git" url="$RepositoryUrl" commit="$Commit" />
  </metadata>
</package>
"@
}
