fn main() {
    if let Err(error) = latia_screenshot::cli::run() {
        if let latia_screenshot::error::AppError::ProtocolVersionMismatch { provided, expected } =
            &error
        {
            let event = latia_screenshot::protocol::Event::Error {
                request_id: None,
                code: error.code().into(),
                message: format!("unsupported protocol version {provided}; expected {expected}"),
                recoverable: false,
            };
            let stdout = std::io::stdout();
            let mut stdout = stdout.lock();
            if let Err(write_error) = latia_screenshot::ipc::write_event(&mut stdout, &event) {
                eprintln!("failed to write protocol error: {write_error}");
            }
        } else {
            eprintln!("{error}");
        }
        std::process::exit(1);
    }
}
