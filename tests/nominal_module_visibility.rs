//! A module without `pub` belongs to its package. Files of the package import it
//! by path. Another package cannot, and members without `pub` stay private.
#[path = "support/nominal_guest.rs"]
mod nominal_guest;
use nominal_guest::{compile_package, run_package};

const SHAPES: &str = "as
  pub define class Square as
    pub val int side;
    pub area(): int { return self.side * self.side; }
  end
  pub fnc doubled(int n): int { return twice(n); }
  fnc twice(int n): int { return n * 2; }
end";
const MAIN: &str = "val shapes.Square s = new shapes.Square(6); return shapes.doubled(s.area());";

fn guest(source: &str, body: &str) -> String {
    format!("import module shapes from {source};\npub fnc main(): int {{ {body} }}")
}

#[test]
fn files_of_one_package_import_a_plain_module() {
    for define in ["define module shapes", "define pub module shapes"] {
        let shapes = format!("{define} {SHAPES}");
        for path in ["\"./shapes.atto\"", "\"+shapes.atto\""] {
            assert_eq!(
                run_package(&guest(path, MAIN), &[("shapes.atto", &shapes)]),
                Some(72),
                "{define} {path}"
            );
        }
    }
}

#[test]
fn a_member_without_pub_stays_private() {
    let shapes = format!("define module shapes {SHAPES}");
    let source = guest("\"./shapes.atto\"", "return shapes.twice(2);");
    let error = compile_package(&source, &[("shapes.atto", &shapes)]).unwrap_err();
    assert!(error.contains("private"), "{error}");
}

#[test]
fn another_package_needs_a_public_module() {
    let app = "[package]\nname = \"@acme.demo.app\"\nversion = \"1.0.0\"\n\
               [dependencies]\n\"@acme.demo.shapes\" = { path = \"./shapes\" }\n";
    let library = "[package]\nname = \"@acme.demo.shapes\"\nversion = \"1.0.0\"\n\
                   [namespaces]\nshapes = \"shapes.atto\"\n[exports]\nshapes = \"shapes\"\n";
    let compile = |define: &str| {
        let shapes = format!("namespace shapes;\n{define} {SHAPES}");
        compile_package(
            &guest("pkg \"@acme.demo.shapes/shapes\"", MAIN),
            &[
                (".atto.pkg.toml", app),
                ("shapes/.atto.pkg.toml", library),
                ("shapes/shapes.atto", &shapes),
            ],
        )
    };
    compile("define pub module shapes").unwrap();
    let error = compile("define module shapes").unwrap_err();
    assert!(error.contains("module is missing or private"), "{error}");
}
