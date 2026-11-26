#![windows_subsystem = "windows"]

use std::{env, process::Command};

fn start_search() -> std::io::Result<()> {
    let search = env::current_exe()?.with_file_name("Titanium.Search.exe");
    Command::new(search).arg("--launcher").spawn()?;
    Ok(())
}

fn main() {
    if start_search().is_err() {
        std::process::exit(1);
    }
}
