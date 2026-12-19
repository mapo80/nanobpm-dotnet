use std::io::{self, BufReader, BufWriter, Write};
use std::process::ExitCode;

fn main() -> ExitCode {
    let args: Vec<String> = std::env::args().skip(1).collect();
    match args.as_slice() {
        [] => {}
        [flag] if flag == "--version" => {
            println!("{}", nanobpm_worker::version_line());
            return ExitCode::SUCCESS;
        }
        _ => {
            eprintln!("usage: nanobpm_worker [--version]");
            return ExitCode::from(nanobpm_worker::EXIT_PROTOCOL as u8);
        }
    }
    let stdin = io::stdin();
    let stdout = io::stdout();
    let mut input = BufReader::with_capacity(64 * 1024, stdin.lock());
    let mut output = BufWriter::with_capacity(64 * 1024, stdout.lock());
    let mut diagnostics = io::stderr();
    let code = nanobpm_worker::serve(&mut input, &mut output, &mut diagnostics);
    let _ = output.flush();
    ExitCode::from(code as u8)
}
