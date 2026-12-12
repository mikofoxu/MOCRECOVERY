use std::path::Path;

use quick_xml::Reader;

use crate::{Error, Result};

use crate::caff::{Compression, write_archive};

/// A CMO3 project before it is encoded into a CAFF archive.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct Cmo3Project {
    main_xml: Vec<u8>,
    resources: Vec<ProjectResource>,
    obfuscation_key: i32,
}

#[derive(Debug, Clone, PartialEq, Eq)]
struct ProjectResource {
    path: String,
    bytes: Vec<u8>,
}

impl Cmo3Project {
    /// Creates a project from its UTF-8 `main.xml` document.
    pub fn new(main_xml: impl Into<Vec<u8>>) -> Self {
        Self {
            main_xml: main_xml.into(),
            resources: Vec::new(),
            obfuscation_key: 42,
        }
    }

    /// Sets the signed 32-bit XOR key stored in the CAFF header.
    pub fn set_obfuscation_key(&mut self, key: i32) {
        self.obfuscation_key = key;
    }

    /// Replaces the generated main document before encoding.
    pub fn set_main_xml(&mut self, xml: Vec<u8>) { self.main_xml = xml; }

    /// Returns the current CAFF obfuscation key.
    pub fn obfuscation_key(&self) -> i32 {
        self.obfuscation_key
    }

    /// Adds or replaces a binary resource at an archive-relative path.
    pub fn insert_resource(&mut self, path: impl Into<String>, bytes: impl Into<Vec<u8>>) {
        let path = path.into();
        let bytes = bytes.into();
        if let Some(resource) = self.resources.iter_mut().find(|entry| entry.path == path) {
            resource.bytes = bytes;
        } else {
            self.resources.push(ProjectResource { path, bytes });
        }
    }

    /// Returns the uncompressed `main.xml` bytes.
    pub fn main_xml(&self) -> &[u8] {
        &self.main_xml
    }

    /// Validates the project's UTF-8 XML document.
    pub fn validate_xml(&self) -> Result<()> {
        let mut reader = Reader::from_reader(self.main_xml.as_slice());
        let mut buffer = Vec::new();
        loop {
            match reader.read_event_into(&mut buffer) {
                Ok(quick_xml::events::Event::Eof) => break,
                Ok(_) => buffer.clear(),
                Err(error) => {
                    return Err(Error::InvalidCmo3(format!("main.xml is invalid: {error}")));
                }
            }
        }
        Ok(())
    }

    /// Encodes the project as a complete `.cmo3` byte buffer.
    pub fn encode(&self) -> Result<Vec<u8>> {
        self.validate_resources()?;
        let mut bytes = Vec::new();
        self.write(&mut bytes)?;
        Ok(bytes)
    }

    /// Returns the bytes of an archive resource.
    pub fn resource(&self, path: &str) -> Option<&[u8]> {
        self.resources.iter().find(|entry| entry.path == path)
            .map(|entry| entry.bytes.as_slice())
    }

    fn validate_resources(&self) -> Result<()> {
        if self.main_xml.is_empty() {
            return Err(Error::InvalidCmo3("main.xml is empty".into()));
        }
        self.validate_xml()?;
        for resource in &self.resources {
            validate_resource_path(&resource.path)?;
        }
        Ok(())
    }

    fn write(&self, output: impl std::io::Write) -> Result<()> {
        let entries = self.resources.iter()
            .map(|entry| (entry.path.as_str(), "", entry.bytes.as_slice(), Compression::Raw))
            .chain(std::iter::once(("main.xml", "main_xml", self.main_xml.as_slice(), Compression::Fast)));
        write_archive(entries, self.obfuscation_key, output)
    }

    /// Encodes and writes a `.cmo3` file.
    ///
    /// # Errors
    ///
    /// Returns an error when conversion fails or the destination cannot be
    /// written.
    pub fn write_to(&self, path: impl AsRef<Path>) -> Result<()> {
        self.validate_resources()?;
        let path = path.as_ref();
        let file = std::fs::File::create(path).map_err(|source| Error::Io {
            path: path.to_path_buf(),
            source,
        })?;
        self.write(file)
    }
}

fn validate_resource_path(path: &str) -> Result<()> {
    if path.is_empty() {
        return Err(Error::InvalidCmo3("resource path is empty".into()));
    }
    let normalized = path.replace('\\', "/");
    if normalized.starts_with('/')
        || normalized.split('/').any(|component| component == "..")
        || normalized == "main.xml"
    {
        return Err(Error::InvalidCmo3(format!(
            "invalid resource path {path:?}"
        )));
    }
    Ok(())
}
