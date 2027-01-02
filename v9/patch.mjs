import fs from 'fs';const f=process.argv[2];let s=fs.readFileSync(f,'utf8');
const r=(a,b)=>{if(s.split(a).length!==2)throw new Error('not once: '+a);s=s.replace(a,()=>b)};
r('    if (text == "empty") return {};','    if (text == "empty") return {};\n    if (text.rfind("hex:", 0) == 0) { std::vector<std::uint8_t> all; for (std::size_t i = 4; i < text.size(); i += 2) all.push_back(static_cast<std::uint8_t>(std::stoul(text.substr(i, 2), nullptr, 16))); return all; }');
r('for (auto& turn : turns[t]) all += answer(turn.get(), kinds) + " ";',`std::string hex;
        for (auto& turn : turns[t]) {
            const TurnResult got = turn.get();
            all += answer(got, kinds) + " ";
            hex += got.status == Status::Ok ? " hex:" : " " + answer(got, kinds);
            if (got.status == Status::Ok) for (std::uint8_t byte : got.payload) { char two[3]; std::snprintf(two, sizeof two, "%02x", byte); hex += two; }
        }
        if (const char* to = std::getenv("ATTO_HEX"); to && t == 0) { std::FILE* out = std::fopen(to, "a"); std::fprintf(out, "%s%s\\n", argv[0], hex.c_str()); std::fclose(out); }`);
fs.writeFileSync(f,s);
