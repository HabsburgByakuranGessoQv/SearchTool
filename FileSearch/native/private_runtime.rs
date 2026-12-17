use super::Result;
use std::{path::Path, process::Command};

pub(crate) fn configure_runtime(command: &mut Command, runtime: &Path) -> Result<()> {
    for (key, _) in std::env::vars_os() {
        let name = key.to_string_lossy().to_ascii_uppercase();
        if ["DOTNET_", "COREHOST_", "CORECLR_", "COMPLUS_", "COR_", "NUGET_", "FILESEARCH_", "JAVA_", "JDK_"]
            .iter().any(|prefix| name.starts_with(prefix))
        {
            command.env_remove(key);
        }
    }
    let system = std::env::var_os("SystemRoot").ok_or("Missing system root")?;
    let system = Path::new(&system);
    command.env("DOTNET_ROOT", runtime).env("DOTNET_ROOT_X64", runtime).env("DOTNET_MULTILEVEL_LOOKUP", "0")
        .env("PATH", std::env::join_paths([system.join("System32"), system.to_owned()])?);
    Ok(())
}
