// SPDX-License-Identifier: MIT
//! Strict JSON for protocol payloads.
//!
//! The protocol rejects a byte-order mark, duplicate object keys and objects
//! or arrays nested more than four levels deep. `serde_json` checks the syntax
//! and UTF-8 but accepts duplicate keys and nests far deeper, so payloads are
//! parsed into [`StrictValue`] first and only then handed to the typed
//! message deserializers.

use std::collections::BTreeSet;
use std::fmt;

use serde::de::{self, Deserialize, Deserializer, MapAccess, SeqAccess, Visitor};
use serde_json::{Map, Number, Value};

use crate::error::{ProtocolError, Result};

/// Deepest allowed JSON nesting, counting the outermost object as level 1.
pub const MAX_JSON_DEPTH: usize = 4;

const UTF8_BOM: [u8; 3] = [0xEF, 0xBB, 0xBF];

/// A JSON value that remembers object order and rejects duplicate keys.
#[derive(Debug, Clone, PartialEq)]
pub enum StrictValue {
    Null,
    Bool(bool),
    Number(Number),
    String(String),
    Array(Vec<StrictValue>),
    Object(Vec<(String, StrictValue)>),
}

impl StrictValue {
    fn depth(&self, current: usize) -> Result<()> {
        match self {
            Self::Array(items) => {
                let next = current + 1;
                if next > MAX_JSON_DEPTH {
                    return Err(ProtocolError::bad_message(format!(
                        "JSON is nested more than {MAX_JSON_DEPTH} levels"
                    )));
                }
                items.iter().try_for_each(|item| item.depth(next))
            }
            Self::Object(fields) => {
                let next = current + 1;
                if next > MAX_JSON_DEPTH {
                    return Err(ProtocolError::bad_message(format!(
                        "JSON is nested more than {MAX_JSON_DEPTH} levels"
                    )));
                }
                fields.iter().try_for_each(|(_, value)| value.depth(next))
            }
            _ => Ok(()),
        }
    }

    /// Convert to `serde_json::Value`. Duplicate keys are already rejected.
    pub fn into_value(self) -> Value {
        match self {
            Self::Null => Value::Null,
            Self::Bool(value) => Value::Bool(value),
            Self::Number(value) => Value::Number(value),
            Self::String(value) => Value::String(value),
            Self::Array(items) => {
                Value::Array(items.into_iter().map(StrictValue::into_value).collect())
            }
            Self::Object(fields) => {
                let mut map = Map::new();
                for (key, value) in fields {
                    map.insert(key, value.into_value());
                }
                Value::Object(map)
            }
        }
    }
}

impl<'de> Deserialize<'de> for StrictValue {
    fn deserialize<D>(deserializer: D) -> std::result::Result<Self, D::Error>
    where
        D: Deserializer<'de>,
    {
        deserializer.deserialize_any(StrictVisitor)
    }
}

struct StrictVisitor;

impl<'de> Visitor<'de> for StrictVisitor {
    type Value = StrictValue;

    fn expecting(&self, formatter: &mut fmt::Formatter<'_>) -> fmt::Result {
        formatter.write_str("a JSON value")
    }

    fn visit_bool<E>(self, value: bool) -> std::result::Result<Self::Value, E> {
        Ok(StrictValue::Bool(value))
    }

    fn visit_i64<E>(self, value: i64) -> std::result::Result<Self::Value, E> {
        Ok(StrictValue::Number(Number::from(value)))
    }

    fn visit_u64<E>(self, value: u64) -> std::result::Result<Self::Value, E> {
        Ok(StrictValue::Number(Number::from(value)))
    }

    fn visit_f64<E>(self, value: f64) -> std::result::Result<Self::Value, E>
    where
        E: de::Error,
    {
        Number::from_f64(value)
            .map(StrictValue::Number)
            .ok_or_else(|| E::custom("JSON number is not finite"))
    }

    fn visit_str<E>(self, value: &str) -> std::result::Result<Self::Value, E> {
        Ok(StrictValue::String(value.to_owned()))
    }

    fn visit_string<E>(self, value: String) -> std::result::Result<Self::Value, E> {
        Ok(StrictValue::String(value))
    }

    fn visit_none<E>(self) -> std::result::Result<Self::Value, E> {
        Ok(StrictValue::Null)
    }

    fn visit_unit<E>(self) -> std::result::Result<Self::Value, E> {
        Ok(StrictValue::Null)
    }

    fn visit_seq<A>(self, mut seq: A) -> std::result::Result<Self::Value, A::Error>
    where
        A: SeqAccess<'de>,
    {
        let mut items = Vec::new();
        while let Some(item) = seq.next_element()? {
            items.push(item);
        }
        Ok(StrictValue::Array(items))
    }

    fn visit_map<A>(self, mut map: A) -> std::result::Result<Self::Value, A::Error>
    where
        A: MapAccess<'de>,
    {
        let mut seen = BTreeSet::new();
        let mut fields = Vec::new();
        while let Some(key) = map.next_key::<String>()? {
            if !seen.insert(key.clone()) {
                return Err(de::Error::custom(format!("duplicate object key {key:?}")));
            }
            let value = map.next_value()?;
            fields.push((key, value));
        }
        Ok(StrictValue::Object(fields))
    }
}

/// Parse one JSON value with the protocol's strict rules.
pub fn parse_strict(bytes: &[u8]) -> Result<Value> {
    if bytes.starts_with(&UTF8_BOM) {
        return Err(ProtocolError::bad_message(
            "JSON payload starts with a byte-order mark",
        ));
    }
    let strict: StrictValue = serde_json::from_slice(bytes)
        .map_err(|error| ProtocolError::bad_message(format!("invalid JSON: {error}")))?;
    strict.depth(0)?;
    Ok(strict.into_value())
}

/// Serialize a value as compact UTF-8 JSON.
pub fn to_vec<T: serde::Serialize>(value: &T) -> Result<Vec<u8>> {
    serde_json::to_vec(value)
        .map_err(|error| ProtocolError::bad_message(format!("cannot encode JSON: {error}")))
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::error::ErrorCode;

    fn code(bytes: &[u8]) -> ErrorCode {
        parse_strict(bytes).unwrap_err().code()
    }

    #[test]
    fn accepts_plain_values() {
        let value = parse_strict(br#"{"a":1,"b":[true,null,"x"]}"#).unwrap();
        assert_eq!(value["a"], 1);
        assert_eq!(value["b"][2], "x");
    }

    #[test]
    fn rejects_duplicate_keys() {
        assert_eq!(code(br#"{"a":1,"a":2}"#), ErrorCode::BadMessage);
        assert_eq!(code(br#"{"a":{"b":1,"b":2}}"#), ErrorCode::BadMessage);
    }

    #[test]
    fn rejects_deep_nesting() {
        // Four containers are allowed.
        assert!(parse_strict(br#"{"a":{"b":[{"c":1}]}}"#).is_ok());
        // Five are not.
        assert_eq!(code(br#"{"a":{"b":[{"c":[[1]]}]}}"#), ErrorCode::BadMessage);
    }

    #[test]
    fn rejects_bom_and_trailing_data() {
        let mut with_bom = UTF8_BOM.to_vec();
        with_bom.extend_from_slice(br#"{"a":1}"#);
        assert_eq!(code(&with_bom), ErrorCode::BadMessage);
        assert_eq!(code(br#"{"a":1} trailing"#), ErrorCode::BadMessage);
    }

    #[test]
    fn rejects_invalid_utf8() {
        assert_eq!(
            code(&[b'{', b'"', 0xFF, b'"', b':', b'1', b'}']),
            ErrorCode::BadMessage
        );
    }
}
