namespace ClipboardManager.Core.Services;

/// <summary>
/// Curated offline wordlist (960 unique, easy-to-type, workplace-safe English words ≈ 9.9 bits/word)
/// spanning A–Z for generating memorable passphrases without any network access.
/// </summary>
internal static class PassphraseWordList
{
    public static readonly string[] Words =
    {
        // Row 1-2: A (32)
        "acorn", "actor", "adapt", "agate", "agent", "agree", "ahead", "alarm", "album", "alder", "alert", "align", "alive", "allow", "alloy", "aloha",
        "alpha", "amber", "amuse", "angel", "angle", "apple", "apron", "arbor", "arena", "armor", "aroma", "arrow", "aspen", "atlas", "attic", "azure",
        // Row 3-4: B (32)
        "bacon", "badge", "bagel", "baker", "banjo", "basil", "basin", "batch", "beach", "beard", "beech", "berry", "birch", "bison", "blade", "blank",
        "blast", "blaze", "blend", "blimp", "bliss", "block", "bloom", "board", "bonus", "booth", "brace", "braid", "brain", "brand", "brass", "brave",
        // Row 5-6: C (32)
        "bread", "brick", "brief", "brisk", "brook", "broom", "brown", "brush", "buddy", "bugle", "cabin", "cable", "cacao", "cache", "cacti", "cadet",
        "camel", "cameo", "canal", "candy", "canoe", "cargo", "carol", "cedar", "cello", "chain", "chair", "chalk", "champ", "charm", "chart", "chess",
        // Row 7-8: C2-D (32)
        "chief", "chili", "chill", "chime", "chirp", "choir", "chord", "cider", "civic", "claim", "clamp", "clasp", "clean", "clear", "click", "cliff",
        "climb", "cloak", "clock", "clone", "cloud", "clove", "coach", "coast", "cobra", "cocoa", "comet", "coral", "corgi", "couch", "court", "craft",
        // Row 9-10: D-E (32)
        "crane", "crate", "cream", "creek", "crepe", "crest", "crisp", "crown", "crumb", "crust", "cubic", "cumin", "curry", "curve", "cycle", "daisy",
        "dance", "datum", "debut", "decor", "decoy", "delta", "denim", "depot", "depth", "derby", "diner", "dingo", "disco", "diver", "donut", "dough",
        // Row 11-12: D2-F (32)
        "dozen", "draft", "drake", "drama", "dream", "dress", "drift", "drill", "drink", "drive", "droid", "drone", "druid", "dunes", "dusty", "eager",
        "eagle", "early", "earth", "easel", "ebony", "egret", "eight", "elbow", "elder", "elite", "ember", "enjoy", "enter", "entry", "envoy", "epoch",
        // Row 13-14: F-G (32)
        "equal", "equip", "essay", "ether", "ethic", "ethos", "event", "every", "evoke", "exact", "excel", "extra", "fable", "facet", "fairy", "faith",
        "fancy", "fauna", "favor", "feast", "fence", "ferns", "ferry", "fetch", "fiber", "field", "fifth", "fifty", "final", "finch", "first", "fjord",
        // Row 15-16: F2-G (32)
        "flair", "flake", "flame", "flare", "flash", "flask", "fleet", "flick", "flint", "float", "flock", "floor", "flora", "flour", "fluid", "fluke",
        "flume", "flush", "flute", "focal", "focus", "foggy", "folio", "force", "forge", "forte", "forum", "found", "foyer", "frame", "fresh", "frost",
        // Row 17-18: G-H (32)
        "fruit", "fudge", "fungi", "fuzzy", "gamer", "gamma", "gamut", "gauge", "gavel", "gecko", "geese", "genie", "genre", "ghost", "giant", "glade",
        "glare", "glass", "glaze", "gleam", "glide", "glint", "globe", "glory", "gloss", "glove", "glyph", "gnome", "golem", "goose", "gourd", "grace",
        // Row 19-20: G2-I (32)
        "grade", "grain", "grand", "grant", "grape", "graph", "grasp", "grass", "gravy", "graze", "great", "green", "greet", "grill", "group", "grove",
        "guard", "guava", "guest", "guide", "guild", "habit", "haiku", "handy", "happy", "hardy", "haste", "hatch", "haven", "hazel", "heart", "heath",
        // Row 21-22: H2-L (32)
        "heavy", "hedge", "helix", "hello", "herbs", "heron", "hiker", "hills", "hinge", "hippo", "hobby", "hoist", "holly", "honey", "honor", "horse",
        "hotel", "hound", "house", "hover", "human", "humid", "humor", "husky", "hydra", "icing", "ideal", "idiom", "igloo", "image", "inbox", "index",
        // Row 23-24: I-M (32)
        "indie", "ingot", "inlet", "inner", "input", "intro", "ionic", "islet", "ivory", "jaunt", "jazzy", "jeans", "jelly", "jewel", "jiffy", "jingle",
        "jolly", "joust", "judge", "juice", "juicy", "jumbo", "karma", "kayak", "kebab", "khaki", "kiosk", "kites", "kitty", "knack", "knead", "koala",
        // Row 25-26: L-N (32)
        "krill", "label", "ladle", "lakes", "lamps", "lance", "lapel", "larch", "large", "laser", "lasso", "latch", "latte", "laugh", "layer", "leafy",
        "learn", "ledge", "lemon", "lemur", "level", "lever", "light", "lilac", "limes", "limit", "linen", "lions", "llama", "lobby", "local", "lodge",
        // Row 27-28: L2-P (32)
        "lofty", "logic", "lotus", "loyal", "lucid", "lucky", "lunar", "lunch", "lyric", "macro", "magic", "magma", "maize", "major", "maker", "mango",
        "manor", "maple", "march", "marsh", "mason", "match", "matte", "mauve", "mayor", "medal", "media", "melon", "mercy", "merge", "merit", "merry",
        // Row 29-30: M-R (32)
        "metal", "meter", "metro", "micro", "mirth", "misty", "mocha", "model", "modem", "monks", "month", "moose", "moral", "mossy", "motif", "motor",
        "mount", "mouse", "movie", "mural", "music", "nacho", "naive", "naval", "nectar", "nerve", "nexus", "niche", "noble", "nomad", "north", "novel",
        // Row 31-32: O-Z (32)
        "oasis", "ocean", "olive", "omega", "onion", "onset", "opera", "optic", "orbit", "otter", "ounce", "outer", "ovoid", "oxide", "ozone", "panda",
        "panel", "paper", "parka", "pasta", "patch", "patio", "pause", "peach", "pearl", "pecan", "pedal", "penny", "perch", "petal", "piano", "pixel",
        // Row 33-34: P2-R (32)
        "pizza", "plaid", "plain", "plane", "plank", "plant", "plate", "plaza", "plume", "plush", "polar", "polka", "poncho", "poplar", "porch", "prism",
        "prize", "probe", "promo", "proof", "prose", "proud", "prune", "psalm", "pulse", "pupil", "quail", "quake", "qualm", "quart", "queen", "query",
        // Row 35-36: Q-S (32)
        "quest", "queue", "quick", "quiet", "quill", "quilt", "quirk", "quite", "quota", "quote", "radar", "radio", "radon", "rainy", "rally", "ramen",
        "ranch", "range", "rapid", "ratio", "raven", "rayon", "reach", "react", "ready", "realm", "rebel", "recap", "regal", "reign", "relax", "relay",
        // Row 37-38: R2-S (32)
        "relic", "remix", "renew", "repay", "resin", "retro", "revel", "rhino", "rhyme", "rider", "ridge", "rifle", "right", "rigid", "rigor", "rinse",
        "ripen", "risen", "rival", "river", "roast", "robin", "robot", "rocky", "rodeo", "rogue", "roman", "roost", "roots", "roses", "rotor", "rouge",
        // Row 39-40: S (32)
        "round", "route", "rover", "royal", "rugby", "ruler", "rumba", "runic", "rural", "sable", "sabre", "saffron", "saint", "salad", "salon", "salsa",
        "salty", "salve", "samba", "sandy", "satin", "sauce", "sauna", "savor", "savvy", "scale", "scalp", "scarf", "scene", "scent", "scone", "scoop",
        // Row 41-42: S2-T (32)
        "scope", "score", "scout", "scrap", "scuba", "sedan", "seeds", "seize", "sense", "sepia", "serif", "serum", "serve", "seven", "shade", "shaft",
        "shake", "shale", "shall", "shame", "shape", "shard", "share", "shark", "sharp", "shave", "shawl", "sheaf", "shear", "sheen", "sheep", "sheer",
        // Row 43-44: T (32)
        "shelf", "shell", "shift", "shine", "shiny", "shire", "shirt", "shoal", "shore", "short", "shout", "shove", "shown", "shrew", "shrub", "shrug",
        "siege", "sight", "sigma", "silky", "silly", "silo", "since", "sinew", "siren", "sixty", "skate", "skein", "skier", "skill", "skimp", "skirt",
        // Row 45-46: T-U (32)
        "table", "taboo", "tacit", "tacky", "taffy", "taiga", "taint", "taken", "talon", "tango", "tangy", "taper", "tapir", "tardy", "tarot", "taste",
        "tasty", "taunt", "tawny", "teach", "tease", "teddy", "tempo", "tenet", "tenor", "tense", "tenth", "tepee", "tepid", "terra", "terse", "thank",
        // Row 47-48: T2-V (32)
        "theft", "theme", "there", "these", "thick", "thief", "thigh", "thing", "think", "third", "thorn", "those", "three", "threw", "throb", "throw",
        "thumb", "thump", "thyme", "tiara", "tibia", "tidal", "tiger", "tight", "tilde", "timer", "timid", "tipsy", "titan", "title", "toast", "today",
        // Row 49-50: U-W (32)
        "token", "tonal", "tonga", "tonic", "tooth", "topaz", "topic", "torch", "torso", "torte", "total", "totem", "touch", "tough", "towel", "tower",
        "toxic", "trace", "track", "tract", "trade", "trail", "train", "trait", "tramp", "trawl", "tread", "treat", "trend", "triad", "trial", "tribe",
        // Row 51-52: U-Z (32)
        "ulcer", "ultra", "umbra", "uncle", "under", "undue", "unify", "union", "unite", "unity", "unlit", "unmet", "until", "upper", "upset", "urban",
        "usage", "usher", "using", "usual", "utter", "vague", "valet", "valid", "valor", "value", "valve", "vapor", "vault", "vaunt", "vegan", "veldt",
        // Row 53-54: V-Z (32)
        "velvet", "venue", "verge", "verse", "verve", "vicar", "video", "vigil", "vigor", "villa", "vinyl", "viola", "viper", "viral", "visor", "vista",
        "vital", "vivid", "vixen", "vocal", "vodka", "vogue", "voice", "voila", "vortex", "voter", "vouch", "vowel", "wacky", "wafer", "wager", "wagon",
        // Row 55-56: W-Z (32)
        "waist", "waive", "waltz", "watch", "water", "waver", "waxen", "weary", "weave", "wedge", "weedy", "weigh", "weird", "whale", "wharf", "wheat",
        "wheel", "whelp", "where", "which", "whiff", "while", "whine", "whiny", "whirl", "whisk", "white", "whole", "whoop", "whose", "widen", "wider",
        // Row 57-58: W2-Z (32)
        "widow", "width", "wield", "wight", "willy", "wimpy", "wince", "winch", "windy", "wiper", "wired", "wiser", "wispy", "witch", "witty", "woken",
        "woman", "women", "woody", "wooer", "wooly", "woozy", "wordy", "world", "worry", "worse", "worst", "worth", "would", "wound", "woven", "wrack",
        // Row 59-60: X-Z (32)
        "wrath", "wreak", "wreck", "wrest", "wring", "wrist", "write", "wrong", "wrote", "wrung", "yacht", "yahoo", "yearn", "yeast", "yield", "yodel",
        "yogic", "young", "youth", "yucca", "zebra", "zesty", "zilch", "zincs", "zingy", "zippy", "zloty", "zonal", "zones", "zooms", "zowie", "zephyr",
    };
}
