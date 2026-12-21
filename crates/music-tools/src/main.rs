use ofplayer_music_tools::{ToolContext, ToolRequest, MAX_REQUEST_BYTES};
use serde_json::json;
use std::{
    io::{self, BufRead, Write},
    sync::{
        atomic::{AtomicBool, Ordering},
        Arc, Mutex,
    },
};

fn read_bounded_line(reader: &mut impl BufRead) -> Result<Option<String>, String> {
    let mut result = Vec::new();
    loop {
        let buf = reader.fill_buf().map_err(|e| e.to_string())?;
        if buf.is_empty() {
            break;
        }
        let end = buf.iter().position(|b| *b == b'\n');
        let take = end.map_or(buf.len(), |i| i + 1);
        if result.len() + take > MAX_REQUEST_BYTES {
            return Err("Request exceeds 8 MiB.".into());
        }
        result.extend_from_slice(&buf[..take]);
        reader.consume(take);
        if end.is_some() {
            break;
        }
    }
    if result.is_empty() {
        Ok(None)
    } else {
        String::from_utf8(result)
            .map(Some)
            .map_err(|_| "Request is not UTF-8.".into())
    }
}
fn main() {
    let mut reader = io::BufReader::new(io::stdin());
    let request: ToolRequest = match read_bounded_line(&mut reader)
        .and_then(|line| line.ok_or("Missing request.".to_string()))
        .and_then(|line| serde_json::from_str(&line).map_err(|e| e.to_string()))
    {
        Ok(request) => request,
        Err(message) => {
            println!(
                "{}",
                json!({"version":1,"id":"","type":"error","error":{"code":"invalid_request","message":message}})
            );
            std::process::exit(2);
        }
    };
    if let Err(message) = ofplayer_music_tools::validate_request(&request) {
        println!(
            "{}",
            json!({"version":1,"id":request.id,"type":"error","error":{"code":"invalid_request","message":message}})
        );
        std::process::exit(2);
    }
    let cancelled = Arc::new(AtomicBool::new(false));
    let cancel_reader = cancelled.clone();
    std::thread::spawn(move || {
        while let Ok(Some(line)) = read_bounded_line(&mut reader) {
            if serde_json::from_str::<serde_json::Value>(&line)
                .ok()
                .is_some_and(|v| v["cancel"] == true)
            {
                cancel_reader.store(true, Ordering::Release);
                break;
            }
        }
    });
    let output = Arc::new(Mutex::new(io::stdout()));
    let progress_output = output.clone();
    let id = request.id.clone();
    let context = ToolContext::new(cancelled.clone(), move |fraction, phase| {
        if let Ok(mut stdout) = progress_output.lock() {
            let _ = writeln!(
                stdout,
                "{}",
                json!({"version":1,"id":id,"type":"progress","progress":fraction,"phase":phase})
            );
            let _ = stdout.flush();
        }
    });
    let result = ofplayer_music_tools::execute(&request, &context).and_then(|value| {
        context.check_cancelled()?;
        Ok(value)
    });
    let (event, exit) = match result {
        Ok(value) => (
            json!({"version":1,"id":request.id,"type":"result","result":value}),
            0,
        ),
        Err(mut message) => {
            let code = if cancelled.load(Ordering::Acquire) || message == "cancelled" {
                "cancelled"
            } else {
                "tool_failed"
            };
            let completed = context.completed_items();
            if !completed.is_empty() {
                message.push_str(&format!(
                    " {} completed file operation(s) were retained; no rollback was performed.",
                    completed.len()
                ));
            }
            (
                json!({"version":1,"id":request.id,"type":"error","error":{"code":code,"message":message,"completed":completed}}),
                1,
            )
        }
    };
    if let Ok(mut stdout) = output.lock() {
        let _ = writeln!(stdout, "{event}");
        let _ = stdout.flush();
    }
    std::process::exit(exit);
}
